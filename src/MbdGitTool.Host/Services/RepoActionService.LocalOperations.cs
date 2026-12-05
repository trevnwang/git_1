using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using MbdGitTool.Core.Contracts;
using MbdGitTool.Core.Security;

namespace MbdGitTool.Host.Services;

public sealed partial class RepoActionService
{
    internal async Task<CommandResult?> CheckLocalOperationSafetyAsync(string localPath, CancellationToken cancellationToken)
    {
        var gitDirectory = LocalScanner.ResolveGitDirectory(localPath);
        if (gitDirectory is null)
            return CommandResult.Failure(BridgeErrorCodes.RepoNotLocal, "无法解析本地 Git 目录");
        if (LocalScanner.HasInProgressMarker(gitDirectory) || File.Exists(Path.Combine(gitDirectory, "index.lock")))
            return CommandResult.Failure(BridgeErrorCodes.RepoBusy, "仓库存在进行中的 Git 操作，请先完成或中止");

        var topLevel = await _git.RunAsync(localPath, new[] { "rev-parse", "--show-toplevel" }, cancellationToken)
            .ConfigureAwait(false);
        var actualPath = topLevel.Success ? PathPolicy.TryCanonicalize(topLevel.TrimmedStdout) : null;
        if (actualPath is null || !actualPath.Equals(localPath, StringComparison.OrdinalIgnoreCase))
            return CommandResult.Failure(BridgeErrorCodes.RepoNotLocal, "本地 Git 工作区无效或仓库根目录已变化");
        var status = await _git.RunAsync(localPath, new[] { "status", "--porcelain" }, cancellationToken)
            .ConfigureAwait(false);
        if (!status.Success) return MapGitFailure("本地安全检查", status, cancellationToken);
        var conflicts = await _git.RunAsync(localPath, new[] { "diff", "--name-only", "--diff-filter=U" }, cancellationToken)
            .ConfigureAwait(false);
        if (!conflicts.Success) return MapGitFailure("本地安全检查", conflicts, cancellationToken);
        return conflicts.TrimmedStdout.Length == 0 ? null
            : CommandResult.Failure(BridgeErrorCodes.ActionNotAllowed, "仓库存在未解决的冲突，请先处理");
    }

    internal async Task<string?> FetchForLocalOperationAsync(
        string localPath, bool offline, CancellationToken cancellationToken)
    {
        if (offline) return "离线：已跳过 fetch，远端状态未更新";
        var origin = await _git.RunAsync(localPath, new[] { "remote", "get-url", "origin" }, cancellationToken)
            .ConfigureAwait(false);
        if (origin.Canceled && cancellationToken.IsCancellationRequested)
            throw new OperationCanceledException(cancellationToken);
        if (!origin.Success || string.IsNullOrWhiteSpace(origin.TrimmedStdout))
            return "未配置或无法读取 origin，已跳过 fetch，远端状态未更新";
        var (scopeFailure, environment) =
            await PrepareCredentialEnvironmentAsync(localPath, "FETCH", cancellationToken).ConfigureAwait(false);
        if (scopeFailure is not null)
            return "fetch 未执行：" + scopeFailure.Error!.Message + "；远端状态未更新";
        var fetch = await _git.RunAsync(localPath, new[] { "fetch", "--prune", "origin" }, cancellationToken,
            GitCli.DefaultTimeout, environment).ConfigureAwait(false);
        if (fetch.Success) return null;
        var failure = MapGitFailure("FETCH", fetch, cancellationToken);
        return failure.Error!.Message + "；远端状态未更新";
    }
}
