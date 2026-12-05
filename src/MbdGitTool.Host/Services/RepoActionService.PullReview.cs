using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using MbdGitTool.Core.Contracts;
using MbdGitTool.Core.Domain;
using MbdGitTool.Core.Security;

namespace MbdGitTool.Host.Services;

internal sealed record PullPreflightItem(
    string ComponentId,
    string RepoType,
    string? RepoName,
    string? LocalPath,
    string? Branch,
    string? LocalHead,
    string? RemoteHead,
    string? OriginHash,
    string State,
    string? ErrorCode,
    string? Message);

public sealed partial class RepoActionService
{
    internal async Task<PullPreflightItem> ReviewPullAsync(
        string componentId,
        string repoType,
        RepoRef? repo,
        CancellationToken cancellationToken)
    {
        PullPreflightItem Fail(string code, string message) =>
            new(componentId, repoType, repo is null ? null : RepoResolver.RepoName(repo),
                null, null, null, null, null, "FAILED", code, message);

        if (repo is null)
            return Fail(BridgeErrorCodes.NotFound, "仓库不在当前快照，无法预检");
        var path = PathPolicy.TryCanonicalize(repo.Repo.LocalPath);
        if (!repo.Repo.IsLocal || path is null || !Directory.Exists(path) || !IsGitRepository(path))
            return Fail(BridgeErrorCodes.RepoNotLocal, "本地仓库不存在或不可用，无法预检");
        if (NormalizeState(repo.Repo.State) == "INVALID")
            return Fail(BridgeErrorCodes.ActionNotAllowed, "仓库绑定无效，请先修复 origin 和仓库位置");

        using var lease = await AcquireRepoLockAsync(path, cancellationToken).ConfigureAwait(false);
        var safety = await CheckPullWorktreeAsync(path, cancellationToken).ConfigureAwait(false);
        if (safety is not null) return Fail(safety.Error!.Code, safety.Error.Message);

        var origin = await _git.RunAsync(path, new[] { "remote", "get-url", "origin" }, cancellationToken)
            .ConfigureAwait(false);
        if (!origin.Success)
        {
            var failure = MapGitFailure("PULL origin 检查", origin, cancellationToken);
            return Fail(failure.Error!.Code, failure.Error.Message);
        }
        if (!LocalScanner.OriginMatches(origin.TrimmedStdout, Path.GetFileName(path),
                LocalScanner.BuildGiteaBaseUri(_originConfig), _originConfig))
            return Fail(BridgeErrorCodes.ActionNotAllowed, "origin 与当前仓库绑定不匹配，请先修复后重新预检");
        var originHash = HashOrigin(origin.TrimmedStdout);

        var branch = await ReadCurrentBranchAsync(path, cancellationToken).ConfigureAwait(false);
        var localHead = await ReadHeadAsync(path, cancellationToken).ConfigureAwait(false);
        if (branch is null || localHead is null)
            return Fail(BridgeErrorCodes.ActionNotAllowed, "PULL 需要当前分支和有效 HEAD；请先修复仓库或检出分支");

        var (scopeFailure, environment) =
            await PrepareCredentialEnvironmentAsync(path, "PULL", cancellationToken).ConfigureAwait(false);
        if (scopeFailure is not null) return Fail(scopeFailure.Error!.Code, scopeFailure.Error.Message);
        var journalEntry = _journal?.Begin("FETCH", componentId, repoType, localHead, path);
        if (_journal is not null && journalEntry is null)
            return Fail(BridgeErrorCodes.IoError, "无法写入操作日志，已停止 PULL 预检 fetch");
        string? remoteHead;
        try
        {
            var (fetchFailure, fetchedHead, _) =
                await FetchBranchHeadAsync(_git, path, branch, environment, cancellationToken).ConfigureAwait(false);
            if (fetchFailure is not null)
            {
                var closed = fetchFailure.Error?.Code == BridgeErrorCodes.Timeout
                    ? _journal?.MarkUnknown(journalEntry)
                    : _journal?.Fail(journalEntry, fetchFailure.Error?.Code ?? BridgeErrorCodes.GitFailed);
                if (closed == false)
                    return Fail(BridgeErrorCodes.ReconcileUnknown, OperationJournal.ClosureFailureMessage);
                return Fail(fetchFailure.Error!.Code, fetchFailure.Error.Message);
            }
            remoteHead = fetchedHead;
            if (_journal?.Complete(journalEntry, localHead) == false)
                return Fail(BridgeErrorCodes.ReconcileUnknown, OperationJournal.ClosureFailureMessage);
        }
        catch
        {
            if (_journal?.MarkUnknown(journalEntry) == false)
                return Fail(BridgeErrorCodes.ReconcileUnknown, OperationJournal.ClosureFailureMessage);
            throw;
        }

        if (!string.Equals(branch, await ReadCurrentBranchAsync(path, cancellationToken).ConfigureAwait(false), StringComparison.Ordinal)
            || !string.Equals(localHead, await ReadHeadAsync(path, cancellationToken).ConfigureAwait(false), StringComparison.OrdinalIgnoreCase))
            return Fail(BridgeErrorCodes.ConcurrentChange, "PULL 预检期间分支或 HEAD 已变化，请重新预检");
        origin = await _git.RunAsync(path, new[] { "remote", "get-url", "origin" }, cancellationToken)
            .ConfigureAwait(false);
        if (!origin.Success || !string.Equals(originHash, HashOrigin(origin.TrimmedStdout), StringComparison.Ordinal))
            return Fail(BridgeErrorCodes.ConcurrentChange, "PULL 预检期间 origin 已变化，请重新预检");
        safety = await CheckPullWorktreeAsync(path, cancellationToken).ConfigureAwait(false);
        if (safety is not null) return Fail(safety.Error!.Code, safety.Error.Message);

        var counts = await _git.RunAsync(
            path, new[] { "rev-list", "--left-right", "--count", localHead + "..." + remoteHead }, cancellationToken)
            .ConfigureAwait(false);
        if (!counts.Success)
        {
            var failure = MapGitFailure("PULL 预检", counts, cancellationToken);
            return Fail(failure.Error!.Code, failure.Error.Message);
        }
        var parts = counts.TrimmedStdout.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length != 2
            || !long.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out var ahead)
            || !long.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out var behind))
            return Fail(BridgeErrorCodes.GitFailed, "无法确定本地和远端提交关系，请检查仓库");
        if (ahead > 0 && behind == 0)
            return Fail(BridgeErrorCodes.ActionNotAllowed, "本地分支领先远端；请先推送或检查分支");

        return new PullPreflightItem(componentId, repoType, RepoResolver.RepoName(repo), path, branch,
            localHead, remoteHead, originHash, ahead > 0 && behind > 0 ? "DIVERGED" : "FAST_FORWARD", null, null);
    }

    private async Task<ActionOutcome> ExecuteReviewedPullAsync(
        string localPath,
        StoredPullPlan plan,
        IReadOnlyDictionary<string, string>? environment,
        CancellationToken cancellationToken)
    {
        var expectedPath = PathPolicy.TryCanonicalize(plan.LocalPath);
        if (expectedPath is null || !string.Equals(expectedPath, localPath, StringComparison.OrdinalIgnoreCase)
            || string.IsNullOrWhiteSpace(plan.Branch) || string.IsNullOrWhiteSpace(plan.LocalHead)
            || string.IsNullOrWhiteSpace(plan.RemoteHead) || string.IsNullOrWhiteSpace(plan.OriginHash)
            || plan.Strategy is not ("FF" or "MERGE" or "REBASE"))
            return PullFailure(BridgeErrorCodes.ConcurrentChange, "PULL 预检计划无效或仓库位置已变化，请重新预检");

        var current = await CheckPullPlanAsync(localPath, plan, cancellationToken).ConfigureAwait(false);
        if (current is not null) return new ActionOutcome(current, string.Empty, string.Empty);
        var safety = await CheckPullWorktreeAsync(localPath, cancellationToken).ConfigureAwait(false);
        if (safety is not null) return new ActionOutcome(safety, string.Empty, string.Empty);

        var (fetchFailure, remoteHead, fetchOutput) =
            await FetchBranchHeadAsync(_git, localPath, plan.Branch, environment, cancellationToken).ConfigureAwait(false);
        if (fetchFailure is not null) return new ActionOutcome(fetchFailure, string.Empty, string.Empty);
        if (!string.Equals(remoteHead, plan.RemoteHead, StringComparison.OrdinalIgnoreCase))
            return PullFailure(BridgeErrorCodes.ConcurrentChange, "远端 HEAD 在 PULL 预检后发生变化；请重新预检");
        current = await CheckPullPlanAsync(localPath, plan, cancellationToken).ConfigureAwait(false);
        if (current is not null) return new ActionOutcome(current, string.Empty, string.Empty);
        safety = await CheckPullWorktreeAsync(localPath, cancellationToken).ConfigureAwait(false);
        if (safety is not null) return new ActionOutcome(safety, string.Empty, string.Empty);
        if (plan.Strategy == "REBASE")
        {
            var ignoredFailure = await CheckRebaseIgnoredFilesAsync(localPath, plan, cancellationToken).ConfigureAwait(false);
            if (ignoredFailure is not null) return new ActionOutcome(ignoredFailure, string.Empty, string.Empty);
        }
        current = await CheckPullPlanAsync(localPath, plan, cancellationToken).ConfigureAwait(false);
        if (current is not null) return new ActionOutcome(current, string.Empty, string.Empty);

        var command = plan.Strategy switch
        {
            "MERGE" => new[] { "-c", "rerere.enabled=false", "merge", "--no-edit", "--no-overwrite-ignore", plan.RemoteHead },
            "REBASE" => new[] { "-c", "rerere.enabled=false", "rebase", "--merge", "--no-autostash",
                "--no-update-refs", "--no-rerere-autoupdate", "--no-fork-point", plan.RemoteHead },
            _ => new[] { "merge", "--ff-only", "--no-overwrite-ignore", plan.RemoteHead }
        };
        var integration = await _git.RunAsync(localPath, command, cancellationToken, WriteTimeout).ConfigureAwait(false);
        if (!integration.Success)
        {
            var conflicts = await _git.RunAsync(
                localPath, new[] { "diff", "--name-only", "--diff-filter=U" }, cancellationToken).ConfigureAwait(false);
            if (conflicts.Success && conflicts.TrimmedStdout.Length > 0 && plan.Strategy is "MERGE" or "REBASE")
            {
                var operation = plan.Strategy == "MERGE" ? "merge" : "rebase";
                return PullFailure(BridgeErrorCodes.GitFailed,
                    $"PULL 出现文件冲突，已保留 Git 冲突状态；请人工解决后执行 git {operation} --continue，或执行 git {operation} --abort");
            }
            if (IsOverwriteRejection(integration))
                return new ActionOutcome(OverwriteFailure("PULL", integration), string.Empty, string.Empty);
            if (IsNonFastForward(integration))
                return PullFailure(BridgeErrorCodes.ConcurrentChange, "PULL 无法按预检计划快进，请重新预检");
            return new ActionOutcome(MapGitFailure("PULL", integration, cancellationToken), string.Empty, string.Empty);
        }

        var output = Truncate(RedactSecrets(Combine(fetchOutput, Combine(integration.Stdout, integration.Stderr))));
        return new ActionOutcome(null, output, $"PULL 完成（{plan.Branch}，{plan.Strategy}）");
    }

    private async Task<CommandResult?> CheckPullPlanAsync(
        string localPath, StoredPullPlan plan, CancellationToken cancellationToken)
    {
        var branch = await ReadCurrentBranchAsync(localPath, cancellationToken).ConfigureAwait(false);
        var head = await ReadHeadAsync(localPath, cancellationToken).ConfigureAwait(false);
        if (!string.Equals(branch, plan.Branch, StringComparison.Ordinal)
            || !string.Equals(head, plan.LocalHead, StringComparison.OrdinalIgnoreCase))
            return CommandResult.Failure(BridgeErrorCodes.ConcurrentChange,
                "本地分支或 HEAD 在 PULL 预检后发生变化；请重新预检");
        var origin = await _git.RunAsync(localPath, new[] { "remote", "get-url", "origin" }, cancellationToken)
            .ConfigureAwait(false);
        if (!origin.Success)
            return MapGitFailure("PULL origin 检查", origin, cancellationToken);
        return string.Equals(plan.OriginHash, HashOrigin(origin.TrimmedStdout), StringComparison.Ordinal)
            ? null
            : CommandResult.Failure(BridgeErrorCodes.ConcurrentChange, "origin 在 PULL 预检后发生变化；请重新预检");
    }

    private static string HashOrigin(string origin) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(origin)));

    private async Task<CommandResult?> CheckPullWorktreeAsync(string localPath, CancellationToken cancellationToken)
    {
        var gitDirectory = LocalScanner.ResolveGitDirectory(localPath);
        if (gitDirectory is null)
            return CommandResult.Failure(BridgeErrorCodes.RepoNotLocal, "无法解析本地 Git 目录");
        if (LocalScanner.HasInProgressMarker(gitDirectory) || File.Exists(Path.Combine(gitDirectory, "index.lock")))
            return CommandResult.Failure(BridgeErrorCodes.RepoBusy, "仓库存在进行中的 Git 操作，请先完成或中止");
        var status = await _git.RunAsync(
            localPath, new[] { "status", "--porcelain", "--untracked-files=all" }, cancellationToken).ConfigureAwait(false);
        if (!status.Success) return MapGitFailure("PULL 预检", status, cancellationToken);
        return status.Stdout.Length == 0 ? null
            : CommandResult.Failure(BridgeErrorCodes.DirtyWorktree, "工作区存在未提交或未跟踪的改动；PULL 未执行");
    }

    internal async Task<(CommandResult? Failure, string? Head, string Output)> FetchBranchHeadAsync(
        GitCli git,
        string localPath,
        string branch,
        IReadOnlyDictionary<string, string>? environment,
        CancellationToken cancellationToken,
        string? trackingRef = null)
    {
        var temporaryRef = "refs/mbd/fetch/" + Guid.NewGuid().ToString("N");
        (CommandResult? Failure, string? Head, string Output) outcome;
        var cleanupFailed = false;
        try
        {
            var source = "+refs/heads/" + branch + ":";
            var args = new List<string> { "fetch", "--no-tags", "--no-write-fetch-head", "origin", source + temporaryRef };
            if (trackingRef is not null) args.Add(source + trackingRef);
            var fetch = await git.RunAsync(localPath, args,
                cancellationToken, NetworkTimeout, environment).ConfigureAwait(false);
            if (!fetch.Success)
            {
                var failure = MapGitFailure("FETCH", fetch, cancellationToken);
                outcome = (CommandResult.Failure(failure.Error! with
                    { Message = (trackingRef is null ? "PULL" : "SYNC") + " 需要成功 fetch；" + failure.Error!.Message }),
                    null, string.Empty);
            }
            else
            {
                var head = await git.RunAsync(localPath, new[] { "rev-parse", "--verify", temporaryRef + "^{commit}" },
                    cancellationToken).ConfigureAwait(false);
                if (!head.Success && (head.Canceled || head.TimedOut))
                    outcome = (MapGitFailure("FETCH 结果检查", head, cancellationToken), null, string.Empty);
                else
                    outcome = !head.Success || head.TrimmedStdout.Length is not (40 or 64)
                        ? (CommandResult.Failure(BridgeErrorCodes.RefNotFound, "fetch 后无法读取远端分支 HEAD"), null, string.Empty)
                        : (null, head.TrimmedStdout, Combine(fetch.Stdout, fetch.Stderr));
            }
        }
        finally
        {
            var existing = await git.RunAsync(localPath, new[] { "rev-parse", "--verify", "--quiet", temporaryRef },
                CancellationToken.None).ConfigureAwait(false);
            if (existing.Success)
            {
                var deleted = await git.RunAsync(localPath,
                    new[] { "update-ref", "-d", temporaryRef, existing.TrimmedStdout }, CancellationToken.None)
                    .ConfigureAwait(false);
                cleanupFailed = !deleted.Success;
            }
            else
            {
                cleanupFailed = existing.TimedOut || existing.Canceled || existing.ExitCode != 1;
            }
            if (cleanupFailed) HostLog.Warn("fetch 临时引用清理失败；请检查仓库 refs/mbd/fetch");
        }
        return cleanupFailed
            ? (CommandResult.Failure(BridgeErrorCodes.GitFailed, "fetch 临时引用清理失败，请检查仓库后重试"), null, string.Empty)
            : outcome;
    }

    private async Task<CommandResult?> CheckRebaseIgnoredFilesAsync(
        string localPath, StoredPullPlan plan, CancellationToken cancellationToken)
    {
        var (failure, overlap) = await GitIgnoredFileGuard.CheckAsync(_git, localPath, new[]
        {
            new[] { "diff", "--name-only", "--no-renames", "-z", plan.LocalHead, plan.RemoteHead, "--" },
            new[] { "log", "--format=", "--name-only", "--no-renames", "-m", "-z",
                plan.RemoteHead + ".." + plan.LocalHead, "--" }
        }, cancellationToken).ConfigureAwait(false);
        if (failure is not null) return MapGitFailure("PULL 文件保护", failure, cancellationToken);
        return overlap
            ? CommandResult.Failure(BridgeErrorCodes.WorktreeOverwrite,
                "Rebase 可能覆盖本地被 Git 忽略的文件，已拒绝；请先安全移走相关文件再重新预检")
            : null;
    }

    private static ActionOutcome PullFailure(string code, string message) =>
        new(CommandResult.Failure(code, message), string.Empty, string.Empty);
}
