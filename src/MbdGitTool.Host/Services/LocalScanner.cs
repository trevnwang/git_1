using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using MbdGitTool.Core.Domain;

namespace MbdGitTool.Host.Services;

/// <summary>本地扫描识别出的一个仓库（仓库全名 + 解析后的组件/类型 + 事实）。</summary>
public sealed record LocalRepoEntry(
    string FullName,
    string ComponentId,
    RepoType RepoType,
    string LocalPath,
    RepoFacts Facts);

/// <summary>本地扫描结果：识别出的仓 + 跳过/告警清单（未绑定仓、reparse point、扫描失败等）。</summary>
public sealed record LocalScanResult(
    IReadOnlyList<LocalRepoEntry> Repos,
    IReadOnlyList<string> Issues,
    bool Succeeded = true)
{
    public static LocalScanResult Empty { get; } = new(Array.Empty<LocalRepoEntry>(), Array.Empty<string>());

    internal IReadOnlyList<string> FailedPaths { get; init; } = Array.Empty<string>();
    internal bool DiscoverySucceeded { get; init; } = true;
}

public sealed record LocalDiscovery(
    IReadOnlyList<string> Repositories,
    IReadOnlyList<string> Issues,
    bool Succeeded);

/// <summary>
/// 本地扫描（SRS §6.3 / §9.3 FR-SCAN-01/02/03）。
/// <para>遍历 <c>workspace_root</c> 直接子目录（深度 1，非递归），识别 <c>.git</c> 目录/文件；</para>
/// <para>采集 §7.2 所需事实（HEAD 形态/分支/upstream/ahead-behind/dirty/untracked/stash/unmerged/进行中/shallow/busy）；</para>
/// <para>跳过 reparse point；单个仓失败记 UNKNOWN + error，不中断整体；所有 git 调用走参数数组（禁止 shell 拼接）。</para>
/// </summary>
public sealed class LocalScanner
{
    private const int MaxParallelism = 8;
    private static readonly IReadOnlyDictionary<string, string> SetupTrace =
        new Dictionary<string, string> { ["GIT_TRACE_SETUP"] = "1" };

    private readonly GitCli _git;

    public LocalScanner(GitCli? git = null) => _git = git ?? new GitCli();

    internal GitCli Git => _git;

    /// <summary>扫描工作区根目录的直接子目录。取消时抛 <see cref="OperationCanceledException"/>。</summary>
    public Task<LocalScanResult> ScanAsync(
        string workspaceRoot,
        AppConfig config,
        CancellationToken cancellationToken = default) =>
        ScanAsync(workspaceRoot, config, null, cancellationToken);

    internal async Task<LocalScanResult> ScanAsync(
        string workspaceRoot,
        AppConfig config,
        Func<IReadOnlyList<string>, CancellationToken, Task>? beforeScan,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(workspaceRoot);
        ArgumentNullException.ThrowIfNull(config);

        var discovery = Discover(workspaceRoot);
        if (beforeScan is not null)
        {
            await beforeScan(discovery.Repositories, cancellationToken).ConfigureAwait(false);
        }

        var scan = await ScanDirectoriesAsync(
            workspaceRoot, config, discovery.Repositories, cancellationToken).ConfigureAwait(false);
        return new LocalScanResult(scan.Repos, discovery.Issues.Concat(scan.Issues)
            .OrderBy(issue => issue, StringComparer.Ordinal).ToArray(), discovery.Succeeded && scan.Succeeded)
        {
            FailedPaths = scan.FailedPaths,
            DiscoverySucceeded = discovery.Succeeded
        };
    }

    internal async Task<LocalFingerprintTarget?> CreateWorktreeFingerprintTargetAsync(
        string directory, CancellationToken cancellationToken)
    {
        var target = LocalFingerprintTarget.Create(directory);
        if (!target.IsWorktree || target.EffectiveHeadRef is null) return target;
        var head = Path.GetRelativePath(target.CommonDirectory, target.EffectiveHeadRef)
            .Replace(Path.DirectorySeparatorChar, '/');
        const string prefix = "refs/heads/";
        if (!head.StartsWith(prefix, StringComparison.Ordinal)) return target;

        var result = await _git.RunAsync(
            directory, new[] { "for-each-ref", "--format=%(refname) %(upstream)", head }, cancellationToken)
            .ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        if (!result.Success) return null;

        var upstream = result.Stdout.Split('\n')
            .Select(line => line.TrimEnd('\r'))
            .Where(line => line.StartsWith(head + " ", StringComparison.Ordinal))
            .Select(line => line[(head.Length + 1)..].Trim())
            .FirstOrDefault();
        var facts = new RepoFacts
        {
            Branch = head[prefix.Length..],
            UpstreamRef = string.IsNullOrEmpty(upstream) ? null : upstream
        };
        return LocalFingerprintTarget.Create(directory, facts);
    }

    public LocalDiscovery Discover(string workspaceRoot)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(workspaceRoot);
        if (!Directory.Exists(workspaceRoot))
        {
            return new LocalDiscovery(
                Array.Empty<string>(),
                new[] { $"工作区根目录不存在：{workspaceRoot}" },
                false);
        }

        var issues = new ConcurrentBag<string>();
        var candidates = CollectCandidates(workspaceRoot, issues, out var succeeded);
        return new LocalDiscovery(
            candidates.OrderBy(path => path, StringComparer.OrdinalIgnoreCase).ToArray(),
            issues.OrderBy(issue => issue, StringComparer.Ordinal).ToArray(),
            succeeded);
    }

    public async Task<LocalScanResult> ScanDirectoriesAsync(
        string workspaceRoot,
        AppConfig config,
        IReadOnlyCollection<string> directories,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(workspaceRoot);
        ArgumentNullException.ThrowIfNull(config);
        ArgumentNullException.ThrowIfNull(directories);

        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(workspaceRoot));
        var candidates = new List<string>(directories.Count);
        var issues = new ConcurrentBag<string>();
        var failedPaths = new ConcurrentBag<string>();
        var failed = 0;
        foreach (var directory in directories.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var fullPath = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory));
            if (!string.Equals(Path.GetDirectoryName(fullPath), root, StringComparison.OrdinalIgnoreCase))
            {
                throw new ArgumentException("Only direct workspace children can be scanned.", nameof(directories));
            }

            if (!Directory.Exists(fullPath))
            {
                continue;
            }

            var name = Path.GetFileName(fullPath);
            if (name.StartsWith('.') || !RepoNameParser.TryParse(name, out _, out _))
            {
                continue;
            }

            try
            {
                if ((File.GetAttributes(fullPath) & FileAttributes.ReparsePoint) != 0)
                {
                    issues.Add($"跳过 reparse point：{fullPath}");
                    continue;
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                issues.Add($"读取目录属性失败：{fullPath}（{ex.GetType().Name}）");
                failedPaths.Add(fullPath);
                Interlocked.Exchange(ref failed, 1);
                continue;
            }

            var dotGit = Path.Combine(fullPath, ".git");
            if (Directory.Exists(dotGit) || File.Exists(dotGit))
            {
                candidates.Add(fullPath);
            }
        }

        var giteaBase = BuildGiteaBaseUri(config);

        var entries = new ConcurrentBag<LocalRepoEntry>();
        await Parallel.ForEachAsync(
            candidates,
            new ParallelOptions
            {
                MaxDegreeOfParallelism = MaxParallelism,
                CancellationToken = cancellationToken
            },
            async (directory, token) =>
            {
                var fullName = Path.GetFileName(directory);
                if (!RepoNameParser.TryParse(fullName, out var componentId, out var repoType))
                {
                    issues.Add($"未绑定仓库（命名不符合 SRS §6.1）：{fullName}");
                    return;
                }

                RepoFacts facts;
                try
                {
                    facts = await ScanRepoAsync(directory, config, giteaBase, token).ConfigureAwait(false);
                    token.ThrowIfCancellationRequested();
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    // 单个仓失败不中断整体：记 UNKNOWN + error（SRS §7.2 优先级 0）。
                    facts = RepoFacts.Failed($"{ex.GetType().Name}: {ex.Message}", directory);
                }

                if (facts.Error is not null)
                {
                    failedPaths.Add(directory);
                    Interlocked.Exchange(ref failed, 1);
                }

                entries.Add(new LocalRepoEntry(fullName, componentId, repoType, directory, facts));
            }).ConfigureAwait(false);

        var orderedRepos = entries
            .OrderBy(e => e.FullName, StringComparer.OrdinalIgnoreCase)
            .ThenBy(e => e.FullName, StringComparer.Ordinal)
            .ToList();
        var orderedIssues = issues.OrderBy(i => i, StringComparer.Ordinal).ToList();
        return new LocalScanResult(orderedRepos, orderedIssues, failed == 0)
        {
            FailedPaths = failedPaths.OrderBy(path => path, StringComparer.OrdinalIgnoreCase).ToArray()
        };
    }

    private static List<string> CollectCandidates(
        string workspaceRoot, ConcurrentBag<string> issues, out bool succeeded)
    {
        var candidates = new List<string>();
        succeeded = true;
        try
        {
            foreach (var directory in Directory.EnumerateDirectories(workspaceRoot))
            {
                AddCandidate(directory, candidates, issues, ref succeeded);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            issues.Add($"读取工作区根目录失败：{ex.Message}");
            succeeded = false;
        }

        return candidates;
    }

    private static void AddCandidate(
        string directory, List<string> candidates, ConcurrentBag<string> issues, ref bool succeeded)
    {
            var name = Path.GetFileName(directory);

            // 隐藏目录一律不纳管（含 .trash / .git 等；D-017 扫描必须排除 .trash）。
            if (name.StartsWith('.'))
            {
                return;
            }

            FileAttributes attributes;
            try
            {
                attributes = File.GetAttributes(directory);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                issues.Add($"读取目录属性失败：{directory}（{ex.GetType().Name}）");
                succeeded = false;
                return;
            }

            // 跳过 reparse point（junction/symlink/OneDrive 占位），不纳管（SRS §6.3）。
            if ((attributes & FileAttributes.ReparsePoint) != 0)
            {
                issues.Add($"跳过 reparse point：{directory}");
                return;
            }

            if (!RepoNameParser.TryParse(name, out _, out _))
            {
                issues.Add($"未绑定仓库（命名不符合 SRS §6.1）：{name}");
                return;
            }

            var dotGit = Path.Combine(directory, ".git");
            if (!Directory.Exists(dotGit) && !File.Exists(dotGit))
            {
                issues.Add($"跳过非 Git 仓库（目录根缺少 .git）：{name}");
                return;
            }

            candidates.Add(directory);
    }

    private async Task<RepoFacts> ScanRepoAsync(
        string directory,
        AppConfig config,
        Uri? giteaBase,
        CancellationToken cancellationToken)
    {
        var facts = new RepoFacts { LocalPath = directory };

        var hasGitDirectory = Directory.Exists(Path.Combine(directory, ".git"));
        var hasGitFile = File.Exists(Path.Combine(directory, ".git"));
        if (!hasGitDirectory && !hasGitFile)
        {
            // 目录存在但不是 git 仓 → INVALID（SRS §6.2/附录 C F-INVALID-NOTREPO）。
            return facts with { IsValidRepo = false };
        }

        var gitDirectory = ResolveGitDirectory(directory);
        if (gitDirectory is null)
        {
            return facts with { IsValidRepo = false };
        }

        facts = facts with
        {
            Busy = File.Exists(Path.Combine(gitDirectory, "index.lock")),
            InProgress = HasInProgressMarker(gitDirectory),
            Shallow = File.Exists(Path.Combine(gitDirectory, "shallow")),
            IsSubmodule = File.Exists(Path.Combine(directory, ".gitmodules"))
        };

        // Git setup trace also reports the resolved worktree; fall back to rev-parse when unavailable.
        var traceEnvironment = string.IsNullOrEmpty(Environment.GetEnvironmentVariable("GIT_TRACE_SETUP"))
            ? SetupTrace : null;
        var origin = await _git
            .RunAsync(directory, new[] { "remote", "get-url", "origin" }, cancellationToken,
                extraEnvironment: traceEnvironment)
            .ConfigureAwait(false);
        if (!TraceConfirmsWorkingDirectory(origin.Stderr, directory))
        {
            var topLevel = await _git
                .RunAsync(directory, new[] { "rev-parse", "--show-toplevel" }, cancellationToken)
                .ConfigureAwait(false);
            if (!topLevel.Success)
            {
                return await WithStashAsync(directory,
                    facts with { Error = $"git rev-parse --show-toplevel 失败：{SafeMessage(topLevel.Stderr)}" },
                    cancellationToken).ConfigureAwait(false);
            }

            if (!PathEquals(topLevel.TrimmedStdout, directory))
            {
                return await WithStashAsync(directory, facts with { IsValidRepo = false }, cancellationToken)
                    .ConfigureAwait(false);
            }
        }

        // origin 校验：必须存在且（配置 Gitea 时）host/org/name 与 Gitea 同名仓一致（SRS §6.2 FR-SCAN-01）。
        if (!origin.Success)
        {
            return await WithStashAsync(directory, facts with { IsValidRepo = false }, cancellationToken)
                .ConfigureAwait(false);
        }

        var directoryName = Path.GetFileName(directory);
        if (!OriginMatches(origin.TrimmedStdout, directoryName, giteaBase, config))
        {
            return await WithStashAsync(directory, facts with { IsValidRepo = false }, cancellationToken)
                .ConfigureAwait(false);
        }

        // 一次 porcelain v2 --branch 拿到 HEAD 形态/分支/upstream/ahead-behind/dirty/untracked/unmerged。
        var statusResult = await _git
            .RunAsync(
                directory,
                new[] { "status", "--porcelain=v2", "--branch" },
                cancellationToken)
            .ConfigureAwait(false);
        if (!statusResult.Success)
        {
            return await WithStashAsync(directory,
                facts with { Error = $"git status 失败：{SafeMessage(statusResult.Stderr)}" },
                cancellationToken).ConfigureAwait(false);
        }

        var status = ParsePorcelainStatus(statusResult.Stdout);
        var includeObjects = status.Detached && status.HeadSha is not null;
        var refArguments = new List<string>
        {
            "for-each-ref",
            includeObjects ? "--format=%(refname)%00%(objectname)%00%(*objectname)" : "--format=%(refname)",
            "refs/tags",
            "refs/stash"
        };
        if (!status.Unborn && !status.Detached && status.Branch is not null)
        {
            var compareRef = status.UpstreamRef is null
                ? $"refs/remotes/origin/{status.Branch}"
                : ToFullUpstreamRef(status.UpstreamRef);
            if (compareRef.StartsWith("refs/", StringComparison.Ordinal)) refArguments.Add(compareRef);
        }

        var refResult = await _git
            .RunAsync(directory, refArguments, cancellationToken)
            .ConfigureAwait(false);
        if (!refResult.Success && includeObjects)
        {
            includeObjects = false;
            refArguments[1] = "--format=%(refname)";
            refResult = await _git.RunAsync(directory, refArguments, cancellationToken).ConfigureAwait(false);
        }

        if (!refResult.Success)
        {
            return facts with { Error = $"git for-each-ref 失败：{SafeMessage(refResult.Stderr)}" };
        }

        var refs = new HashSet<string>(StringComparer.Ordinal);
        var tagsAtHead = new List<string>();
        var incompleteObjects = false;
        foreach (var line in SplitLines(refResult.Stdout))
        {
            var fields = includeObjects ? line.Split('\0') : new[] { line };
            refs.Add(fields[0]);
            if (!includeObjects) continue;
            if (fields.Length != 3)
            {
                incompleteObjects = true;
                continue;
            }

            if (fields[0].StartsWith("refs/tags/", StringComparison.Ordinal)
                && (fields[1].Equals(status.HeadSha, StringComparison.OrdinalIgnoreCase)
                    || fields[2].Equals(status.HeadSha, StringComparison.OrdinalIgnoreCase)))
            {
                tagsAtHead.Add(fields[0]["refs/tags/".Length..]);
            }
        }

        facts = facts with
        {
            Branch = status.Branch,
            HeadSha = status.Unborn ? null : status.HeadSha,
            HeadKind = status.Unborn
                ? HeadKind.Unborn
                : status.Detached ? HeadKind.DetachedCommit : HeadKind.Branch,
            DirtyTracked = status.DirtyTracked,
            DirtyCount = status.DirtyCount,
            StagedCount = status.StagedCount,
            UntrackedCount = status.UntrackedCount,
            Unmerged = status.Unmerged,
            Stashed = refs.Contains("refs/stash"),
            LocalTags = refs.Where(name => name.StartsWith("refs/tags/", StringComparison.Ordinal))
                .Select(name => name["refs/tags/".Length..]).OrderBy(name => name, StringComparer.Ordinal).ToArray()
        };

        if (status.Detached && facts.HeadSha is not null)
        {
            IReadOnlyList<string> tags = tagsAtHead;
            if (!includeObjects || incompleteObjects || tagsAtHead.Count > 1)
            {
                var tagResult = await _git
                    .RunAsync(directory, new[] { "tag", "--points-at", "HEAD" }, cancellationToken)
                    .ConfigureAwait(false);
                tags = tagResult.Success ? SplitLines(tagResult.Stdout) : Array.Empty<string>();
            }

            facts = facts with
            {
                TagsAtHead = tags,
                HeadKind = tags.Count > 0 ? HeadKind.DetachedTag : HeadKind.DetachedCommit
            };
        }

        if (status.Unborn || status.Detached || status.Branch is null)
        {
            return facts;
        }

        return await ResolveUpstreamAsync(directory, facts, status, refs, cancellationToken).ConfigureAwait(false);
    }

    private async Task<RepoFacts> WithStashAsync(
        string directory, RepoFacts facts, CancellationToken cancellationToken)
    {
        var stash = await _git
            .RunAsync(directory, new[] { "rev-parse", "--verify", "--quiet", "refs/stash" }, cancellationToken)
            .ConfigureAwait(false);
        return facts with { Stashed = stash.Success };
    }

    /// <summary>解析 compare_ref（SRS §7.1 D-014）并计算 ahead/behind。</summary>
    private async Task<RepoFacts> ResolveUpstreamAsync(
        string directory,
        RepoFacts facts,
        PorcelainStatus status,
        IReadOnlySet<string> refs,
        CancellationToken cancellationToken)
    {
        if (status.UpstreamRef is not null)
        {
            // porcelain v2 给出短名（origin/main），落事实时规范成完整 ref（§8.1 upstream_ref）。
            var upstreamRef = ToFullUpstreamRef(status.UpstreamRef);
            facts = facts with { UpstreamConfigured = true, UpstreamRef = upstreamRef };

            if (status.HasAheadBehind && status.Ahead is not null && status.Behind is not null)
            {
                return facts with { Ahead = status.Ahead, Behind = status.Behind };
            }

            // 有 upstream 配置但无 ahead/behind：先判断远程跟踪分支是否已被删除（UPSTREAM_GONE）。
            var exists = refs.Contains(upstreamRef);
            if (!upstreamRef.StartsWith("refs/", StringComparison.Ordinal))
            {
                var verify = await _git
                    .RunAsync(
                        directory,
                        new[] { "rev-parse", "--verify", "--quiet", upstreamRef },
                        cancellationToken)
                    .ConfigureAwait(false);
                exists = verify.Success;
            }

            if (!exists)
            {
                return facts with { UpstreamGone = true };
            }

            var relation = await CountRelationAsync(directory, upstreamRef, cancellationToken).ConfigureAwait(false);
            return relation is null
                ? facts
                : facts with { Ahead = relation.Value.Ahead, Behind = relation.Value.Behind };
        }

        // origin 已通过校验；未配置 upstream 时回退到 origin 的同名分支（D-014）。
        if (string.IsNullOrWhiteSpace(status.Branch))
        {
            return facts;
        }

        var remoteBranch = $"refs/remotes/origin/{status.Branch}";
        if (!refs.Contains(remoteBranch))
        {
            // 远程无同名分支 → NO_UPSTREAM(LOCAL_ONLY)。
            return facts;
        }

        var remoteRelation = await CountRelationAsync(directory, remoteBranch, cancellationToken).ConfigureAwait(false);
        return remoteRelation is null
            ? facts with { RemoteBranchExists = true }
            : facts with
            {
                RemoteBranchExists = true,
                Ahead = remoteRelation.Value.Ahead,
                Behind = remoteRelation.Value.Behind
            };
    }

    private static string ToFullUpstreamRef(string shortRef)
    {
        if (shortRef.StartsWith("refs/", StringComparison.Ordinal))
        {
            return shortRef;
        }

        return shortRef.Contains('/', StringComparison.Ordinal)
            ? "refs/remotes/" + shortRef
            : shortRef;
    }

    private async Task<(int Ahead, int Behind)?> CountRelationAsync(
        string directory,
        string compareRef,
        CancellationToken cancellationToken)
    {
        var result = await _git
            .RunAsync(
                directory,
                new[] { "rev-list", "--left-right", "--count", $"HEAD...{compareRef}" },
                cancellationToken)
            .ConfigureAwait(false);
        if (!result.Success)
        {
            return null;
        }

        var parts = result.TrimmedStdout.Split(
            new[] { '\t', ' ', '\r', '\n' },
            StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length < 2
            || !int.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out var ahead)
            || !int.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var behind))
        {
            return null;
        }

        return (ahead, behind);
    }

    private static PorcelainStatus ParsePorcelainStatus(string stdout)
    {
        var status = new PorcelainStatus();
        foreach (var line in stdout.Split('\n'))
        {
            if (line.Length == 0)
            {
                continue;
            }

            if (line.StartsWith("# branch.oid ", StringComparison.Ordinal))
            {
                var value = line["# branch.oid ".Length..].Trim();
                if (value.Equals("(initial)", StringComparison.Ordinal))
                {
                    status = status with { Unborn = true };
                }
                else if (value.Length > 0)
                {
                    status = status with { HeadSha = value };
                }

                continue;
            }

            if (line.StartsWith("# branch.head ", StringComparison.Ordinal))
            {
                var value = line["# branch.head ".Length..].Trim();
                status = value.Equals("(detached)", StringComparison.Ordinal)
                    ? status with { Detached = true }
                    : status with { Branch = value };
                continue;
            }

            if (line.StartsWith("# branch.upstream ", StringComparison.Ordinal))
            {
                var value = line["# branch.upstream ".Length..].Trim();
                if (value.Length > 0)
                {
                    status = status with { UpstreamRef = value };
                }

                continue;
            }

            if (line.StartsWith("# branch.ab ", StringComparison.Ordinal))
            {
                var value = line["# branch.ab ".Length..].Trim();
                var parts = value.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length >= 2
                    && parts[0].StartsWith('+')
                    && parts[1].StartsWith('-')
                    && int.TryParse(parts[0][1..], NumberStyles.Integer, CultureInfo.InvariantCulture, out var ahead)
                    && int.TryParse(parts[1][1..], NumberStyles.Integer, CultureInfo.InvariantCulture, out var behind))
                {
                    status = status with { HasAheadBehind = true, Ahead = ahead, Behind = behind };
                }

                continue;
            }

            if (line.StartsWith("1 ", StringComparison.Ordinal) || line.StartsWith("2 ", StringComparison.Ordinal))
            {
                // porcelain v2：`1 XY ...` / `2 XY ...`，X=index（staged）状态，Y=worktree 状态。
                var x = line.Length > 2 ? line[2] : ' ';
                var stagedChange = x != ' ' && x != '.';
                status = status with
                {
                    DirtyTracked = true,
                    DirtyCount = status.DirtyCount + 1,
                    StagedCount = stagedChange ? status.StagedCount + 1 : status.StagedCount
                };
                continue;
            }

            if (line.StartsWith("u ", StringComparison.Ordinal))
            {
                status = status with { Unmerged = true };
                continue;
            }

            if (line.StartsWith("? ", StringComparison.Ordinal))
            {
                status = status with { UntrackedCount = status.UntrackedCount + 1 };
            }
        }

        return status;
    }

    internal static string? ResolveGitDirectory(string repositoryDirectory)
    {
        var dotGit = Path.Combine(repositoryDirectory, ".git");
        if (Directory.Exists(dotGit))
        {
            return dotGit;
        }

        if (!File.Exists(dotGit))
        {
            return null;
        }

        try
        {
            var content = File.ReadAllText(dotGit).Trim();
            const string prefix = "gitdir:";
            if (!content.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            {
                return null;
            }

            var raw = content[prefix.Length..].Trim();
            if (raw.Length == 0)
            {
                return null;
            }

            var resolved = Path.IsPathRooted(raw)
                ? Path.GetFullPath(raw)
                : Path.GetFullPath(Path.Combine(repositoryDirectory, raw));
            return Directory.Exists(resolved) ? resolved : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    internal static bool HasInProgressMarker(string gitDirectory) =>
        File.Exists(Path.Combine(gitDirectory, "MERGE_HEAD"))
        || File.Exists(Path.Combine(gitDirectory, "CHERRY_PICK_HEAD"))
        || File.Exists(Path.Combine(gitDirectory, "REVERT_HEAD"))
        || File.Exists(Path.Combine(gitDirectory, "BISECT_LOG"))
        || Directory.Exists(Path.Combine(gitDirectory, "rebase-merge"))
        || Directory.Exists(Path.Combine(gitDirectory, "rebase-apply"));

    private static bool PathEquals(string left, string right)
    {
        if (string.IsNullOrWhiteSpace(left) || string.IsNullOrWhiteSpace(right))
        {
            return false;
        }

        static string Normalize(string value) =>
            GitCli.ResolvePhysicalPath(value)
            ?? Path.TrimEndingDirectorySeparator(Path.GetFullPath(value));

        return Normalize(left).Equals(Normalize(right), StringComparison.OrdinalIgnoreCase);
    }

    private static bool TraceConfirmsWorkingDirectory(string stderr, string directory)
    {
        const string marker = "setup: worktree: ";
        foreach (var line in stderr.Split('\n'))
        {
            var position = line.IndexOf(marker, StringComparison.Ordinal);
            if (position < 0) continue;
            var worktree = line[(position + marker.Length)..].TrimEnd('\r');
            try { return PathEquals(worktree, directory); }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or IOException)
            {
                return false;
            }
        }

        return false;
    }

    /// <summary>
    /// origin URL 与目录名（Gitea 同名仓）比对（SRS §6.3）：支持 https/ssh/scp-like 形式。
    /// 未配置 Gitea 时只校验仓库名；配置后额外校验 host/org。
    /// </summary>
    internal static bool OriginMatches(string originUrl, string directoryName, Uri? giteaBase, AppConfig config)
    {
        var normalized = originUrl.Trim();
        if (normalized.Length == 0)
        {
            return false;
        }

        string? host = null;
        string path;

        if (Uri.TryCreate(normalized, UriKind.Absolute, out var uri) && !string.IsNullOrEmpty(uri.Host))
        {
            host = uri.Host;
            path = uri.AbsolutePath;
        }
        else
        {
            // scp-like：git@host:org/name.git
            var colon = normalized.IndexOf(':', StringComparison.Ordinal);
            var at = normalized.IndexOf('@', StringComparison.Ordinal);
            if (colon > 0 && at > 0 && at < colon)
            {
                host = normalized[(at + 1)..colon];
                path = normalized[(colon + 1)..];
            }
            else
            {
                // 本地路径/UNC 不是 Gitea 克隆；仅当未配置 Gitea（本地夹具）时按仓库名宽松校验。
                path = normalized.Replace('\\', '/');
            }
        }

        path = path.TrimEnd('/');
        if (path.EndsWith(".git", StringComparison.OrdinalIgnoreCase))
        {
            path = path[..^4];
        }

        var segments = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length == 0)
        {
            return false;
        }

        var repoName = segments[^1];
        if (!repoName.Equals(directoryName, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (!config.GiteaEnabled)
        {
            return true;
        }

        if (giteaBase is null || !GiteaAliasScope.TryGetBases(giteaBase, config.GiteaAliases, out var bases))
        {
            return false;
        }

        var org = config.GiteaOrg;
        if (Uri.TryCreate(normalized, UriKind.Absolute, out var remote)
            && (remote.Scheme == Uri.UriSchemeHttp || remote.Scheme == Uri.UriSchemeHttps))
        {
            if (!string.IsNullOrEmpty(remote.UserInfo) || !string.IsNullOrEmpty(remote.Query)
                || !string.IsNullOrEmpty(remote.Fragment))
                return false;
            var normalizedPath = NormalizeHttpPath(path);
            return bases.Any(b => b.Scheme.Equals(remote.Scheme, StringComparison.OrdinalIgnoreCase)
                && b.Host.Equals(remote.Host, StringComparison.OrdinalIgnoreCase)
                && b.Port == remote.Port
                && normalizedPath.Equals(
                    NormalizeHttpPath(b.AbsolutePath.TrimEnd('/') + "/" + org + "/" + directoryName),
                    StringComparison.OrdinalIgnoreCase));
        }

        return host is not null && bases.Any(b => host.Equals(b.Host, StringComparison.OrdinalIgnoreCase))
            && segments.Length == 2 && segments[0].Equals(org, StringComparison.OrdinalIgnoreCase);
    }

    private static string NormalizeHttpPath(string path) =>
        "/" + string.Join("/", path.Split('/', StringSplitOptions.RemoveEmptyEntries));

    internal static Uri? BuildGiteaBaseUri(AppConfig config)
    {
        if (!config.GiteaEnabled || string.IsNullOrWhiteSpace(config.GiteaBaseUrl))
        {
            return null;
        }

        return Uri.TryCreate(config.GiteaBaseUrl.Trim().TrimEnd('/'), UriKind.Absolute, out var uri)
               && (uri.Scheme == Uri.UriSchemeHttps || uri.Scheme == Uri.UriSchemeHttp)
            ? uri
            : null;
    }

    private static string SafeMessage(string stderr)
    {
        var message = stderr.Trim();
        if (message.Length == 0)
        {
            return "（无 stderr 输出）";
        }

        var firstLine = message.Split('\n')[0].Trim();
        return firstLine.Length > 300 ? firstLine[..300] : firstLine;
    }

    private static List<string> SplitLines(string text) => text
        .Split('\n')
        .Select(line => line.Trim())
        .Where(line => line.Length > 0)
        .ToList();

    /// <summary>porcelain v2 --branch 的解析中间态。</summary>
    private sealed record PorcelainStatus
    {
        public bool Unborn { get; init; }

        public bool Detached { get; init; }

        public string? Branch { get; init; }

        public string? HeadSha { get; init; }

        public string? UpstreamRef { get; init; }

        public bool HasAheadBehind { get; init; }

        public int? Ahead { get; init; }

        public int? Behind { get; init; }

        public bool DirtyTracked { get; init; }

        public int DirtyCount { get; init; }

    public int StagedCount { get; init; }

        public int UntrackedCount { get; init; }

        public bool Unmerged { get; init; }
    }
}
