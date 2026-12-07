using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using MbdGitTool.Core.Contracts;
using MbdGitTool.Core.Domain;

namespace MbdGitTool.Host.Services;

public enum RemoteSyncStatus
{
    Success,
    AuthenticationFailure,
    Failure
}

public sealed record RemoteSyncOutcome(RemoteSyncStatus Status, int? HttpStatusCode = null);

/// <summary>
/// 快照服务（SRS §12.1 LocalScan/StatusCalc 的 M1 只读实现）：
/// <c>LocalScanner</c> + 可选 <c>GiteaClient</c> → <see cref="SnapshotDto"/>。
/// <para>Source 取值：<c>mock</c>（未配置/根目录不可用）/ <c>local</c>（仅本地扫描）/ <c>local+gitea</c>（远程清单就绪）。</para>
/// <para>远程缺仓 → 组件 <c>BINDING_ERROR(INCOMPLETE)</c>；本地缺克隆 → 单仓 <c>MISSING</c>；</para>
/// <para>远程未就绪（H-01）时本地不完整组件不得判 INVALID/MISSING，统一 <c>UNKNOWN + incomplete</c>。</para>
/// </summary>
public sealed class SnapshotService : IDisposable
{
    private readonly AppConfig _config;
    private readonly LocalScanner _scanner;
    private readonly LocalGitIgnoreDependencies _gitIgnoreDependencies;
    private readonly GiteaClient? _gitea;
    private readonly string? _giteaInitError;
    private readonly Func<string, ILocalWorkspaceWatcher>? _watcherFactory;
    private readonly SemaphoreSlim _refreshGate = new(1, 1);
    private readonly CancellationTokenSource _lifetime = new();
    private readonly object _stateSync = new();
    private readonly object _coordinatorSync = new();
    private readonly TimeProvider _clock = TimeProvider.System;
    private readonly Queue<Action> _publicationQueue = new();

    private PublishedSnapshot _published = new(null, SnapshotIndex.Empty);
    private LocalScanResult? _local;
    private Dictionary<string, RepositoryBaseline> _baselines = new(StringComparer.OrdinalIgnoreCase);
    private Dictionary<string, string> _scanFailures = new(StringComparer.OrdinalIgnoreCase);
    private IReadOnlyList<GiteaRepo>? _remoteRepos;
    private string? _remoteError;
    private string? _remoteFetchAt;
    private DateTimeOffset _lastVerifiedAt;
    private long _epoch;
    private long _manualVersion;
    private long _lastGeneratedTicks;
    private bool _needsRebuild;
    private bool _globalLocalStale = true;
    private bool _disposed;
    private bool _publicationWorkerRunning;
    private LocalRefreshCoordinator? _coordinator;

    public SnapshotService(AppConfig config, LocalScanner? scanner = null)
        : this(config, scanner, (HttpClient?)null)
    {
    }

    internal SnapshotService(AppConfig config, LocalScanner? scanner, HttpClient? remoteHttp)
    {
        _config = config ?? throw new ArgumentNullException(nameof(config));
        _scanner = scanner ?? new LocalScanner(new GitCli(config.WorkspaceRoot));
        _gitIgnoreDependencies = new LocalGitIgnoreDependencies(_scanner.Git);

        if (config.GiteaEnabled)
        {
            try
            {
                _gitea = new GiteaClient(config.GiteaBaseUrl!, config.GiteaOrg!, config.GiteaToken, remoteHttp,
                    allowInsecureHttp: config.AllowInsecureHttp);
            }
            catch (ArgumentException ex)
            {
                // 配置非法不阻断启动：降级为 local，并给出可读原因（不含 token）。
                _giteaInitError = ex.Message;
                HostLog.Warn($"Gitea 客户端初始化失败：{ex.Message}");
            }
        }
    }

    internal SnapshotService(
        AppConfig config,
        LocalScanner? scanner,
        Func<string, ILocalWorkspaceWatcher> watcherFactory,
        TimeProvider? clock = null)
        : this(config, scanner)
    {
        _watcherFactory = watcherFactory;
        _clock = clock ?? TimeProvider.System;
    }

    public AppConfig Config => _config;

    /// <summary>
    /// 新快照按发布顺序在线程池通知；订阅者须自行切换到 UI 线程。
    /// 回调不会持有快照状态锁，也不会阻塞扫描或刷新。
    /// </summary>
    public event Action<SnapshotDto>? SnapshotPublished;

    /// <summary>
    /// 已发布的远端同步结果；未配置远端或取消的同步不产生事件。
    /// 回调按发布顺序在线程池运行，不包含凭据或异常消息。
    /// </summary>
    public event Action<RemoteSyncOutcome>? RemoteSyncCompleted;

    /// <summary>最近一次快照（可能为 null，首次需 Refresh）。</summary>
    public SnapshotDto? Current
    {
        get
        {
            CheckFreshness();
            return Volatile.Read(ref _published).Snapshot;
        }
    }

    /// <summary>最近一次快照的只读索引（组件/仓/本地路径）；供 getRepoTree/getRepoDetail/getComponentDetail 等复用。</summary>
    public SnapshotIndex Index
    {
        get
        {
            CheckFreshness();
            return Volatile.Read(ref _published).Index;
        }
    }

    /// <summary>
    /// 标记旧快照过期并安排重建；保留最近一次成功的数据，且使正在扫描的旧结果失效。
    /// </summary>
    public void Invalidate()
    {
        lock (_stateSync)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            _epoch++;
            _needsRebuild = true;
            MarkStaleUnsafe(forcePublish: true);
        }

        _coordinator?.RequestRebuild();
    }

    /// <summary>读取当前快照；从未刷新过则立即刷新一次（互斥等待时复用已生成的快照，避免重复扫描）。</summary>
    public async Task<SnapshotDto> GetSnapshotAsync(CancellationToken cancellationToken = default)
    {
        EnsureCoordinatorStarted();
        ObjectDisposedException.ThrowIf(_disposed, this);
        var current = Current;
        if (current is not null)
        {
            return current;
        }

        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _lifetime.Token);
        await _refreshGate.WaitAsync(linked.Token).ConfigureAwait(false);
        try
        {
            return Current ?? await BuildAndStoreAsync(fetchRemote: true, linked.Token).ConfigureAwait(false);
        }
        finally
        {
            _refreshGate.Release();
        }
    }

    /// <summary>重新扫描并返回新快照（并发调用串行化，避免重复扫描）。</summary>
    public async Task<SnapshotDto> RefreshAsync(CancellationToken cancellationToken = default)
    {
        EnsureCoordinatorStarted();
        ObjectDisposedException.ThrowIf(_disposed, this);
        long observedManualVersion;
        lock (_stateSync) observedManualVersion = _manualVersion;
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _lifetime.Token);
        await _refreshGate.WaitAsync(linked.Token).ConfigureAwait(false);
        try
        {
            lock (_stateSync)
            {
                if (_manualVersion != observedManualVersion && !_needsRebuild && _published.Snapshot is not null)
                {
                    return _published.Snapshot;
                }
            }

            var snapshot = await BuildAndStoreAsync(fetchRemote: true, linked.Token).ConfigureAwait(false);
            lock (_stateSync)
            {
                if (snapshot.Freshness?.LocalStale != true) _manualVersion++;
            }

            return snapshot;
        }
        finally
        {
            _refreshGate.Release();
        }
    }

    private async Task<SnapshotDto> BuildAndStoreAsync(bool fetchRemote, CancellationToken cancellationToken)
    {
        while (true)
        {
            long epoch;
            IReadOnlyDictionary<string, RepositoryBaseline> previousBaselines;
            lock (_stateSync)
            {
                epoch = _epoch;
                previousBaselines = _baselines;
            }

            BuiltSnapshot built;
            var worktreesBefore = new Dictionary<string, WorktreeObservation>(StringComparer.OrdinalIgnoreCase);
            var ignoresBefore = new Dictionary<string, GitIgnoreObservation>(StringComparer.OrdinalIgnoreCase);
            try
            {
                built = await BuildAsync(
                    fetchRemote, worktreesBefore, ignoresBefore, previousBaselines, epoch, cancellationToken)
                    .ConfigureAwait(false);
                MarkChangedWorktrees(built.Baselines, built.Baselines.Keys.ToArray(), worktreesBefore, previousBaselines);
                MarkChangedGitIgnores(built.Baselines, built.Baselines.Keys.ToArray(), ignoresBefore, previousBaselines);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                lock (_stateSync)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    ObjectDisposedException.ThrowIf(_disposed, this);
                    if (epoch != _epoch) continue;
                    HostLog.Warn($"本地扫描失败：{ex.GetType().Name}");
                    if (ex is LocalScanFailedException scanFailure
                        && _local is not null
                        && scanFailure.Partial.DiscoverySucceeded
                        && scanFailure.Partial.FailedPaths.Count > 0)
                    {
                        var previous = _published.Snapshot!;
                        var partial = scanFailure.Partial;
                        var baselines = new Dictionary<string, RepositoryBaseline>(
                            _baselines, StringComparer.OrdinalIgnoreCase);
                        var failures = new Dictionary<string, string>(_scanFailures, StringComparer.OrdinalIgnoreCase);
                        var paths = _local.Repos.Select(repo => repo.LocalPath)
                            .Concat(partial.Repos.Select(repo => repo.LocalPath))
                            .Concat(partial.FailedPaths)
                            .ToHashSet(StringComparer.OrdinalIgnoreCase);
                        var merged = MergeScan(
                            _local, baselines, failures, paths, partial, partial.Issues, worktreesBefore, ignoresBefore);
                        MarkChangedWorktrees(baselines,
                            partial.Repos.Where(repo => repo.Facts.Error is null).Select(repo => repo.LocalPath),
                            worktreesBefore, previousBaselines);
                        MarkChangedGitIgnores(baselines,
                            partial.Repos.Where(repo => repo.Facts.Error is null).Select(repo => repo.LocalPath),
                            ignoresBefore, previousBaselines);
                        var pendingRepositories = PendingRepositories(baselines);
                        _local = PreservePendingRepositories(merged, _local, pendingRepositories);
                        _baselines = baselines;
                        _scanFailures = failures;
                        _needsRebuild = _coordinator?.WatcherHealthy != true;
                        _globalLocalStale |= _needsRebuild || _lastVerifiedAt == default
                            || _clock.GetUtcNow() - _lastVerifiedAt >= TimeSpan.FromSeconds(30);
                        var snapshot = CreateLocalSnapshot(_local, _remoteRepos, _remoteError, _remoteFetchAt);
                        snapshot = snapshot with
                        {
                            Freshness = snapshot.Freshness! with { LocalScanAt = previous.Freshness?.LocalScanAt }
                        };
                        PublishUnsafe(WithLocalStale(
                            snapshot, true, _globalLocalStale ? null : failures, previous, pendingRepositories));
                        return _published.Snapshot!;
                    }

                    _epoch++;
                    _needsRebuild = true;
                    if (_published.Snapshot is null || (_local is null && _published.Snapshot.Source == "mock"))
                    {
                        _local = (ex as LocalScanFailedException)?.Partial;
                        if (_local is { DiscoverySucceeded: true, FailedPaths.Count: > 0 } initial)
                        {
                            var baselines = new Dictionary<string, RepositoryBaseline>(StringComparer.OrdinalIgnoreCase);
                            var failures = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                            var paths = initial.Repos.Select(repo => repo.LocalPath)
                                .Concat(initial.FailedPaths)
                                .ToHashSet(StringComparer.OrdinalIgnoreCase);
                            _local = MergeScan(
                                LocalScanResult.Empty, baselines, failures, paths, initial, initial.Issues,
                                worktreesBefore, ignoresBefore);
                            MarkChangedWorktrees(baselines,
                                initial.Repos.Where(repo => repo.Facts.Error is null).Select(repo => repo.LocalPath),
                                worktreesBefore, previousBaselines);
                            MarkChangedGitIgnores(baselines,
                                initial.Repos.Where(repo => repo.Facts.Error is null).Select(repo => repo.LocalPath),
                                ignoresBefore, previousBaselines);
                            _baselines = baselines;
                            _scanFailures = failures;
                            _needsRebuild = _coordinator?.WatcherHealthy != true;
                        }

                        var partial = _local is null
                            ? CreateSnapshot(
                                "local", _config.WorkspaceRoot, $"本地扫描失败（{ex.GetType().Name}）",
                                Array.Empty<ComponentDto>())
                            : CreateLocalSnapshot(_local, null, _giteaInitError, null);
                        partial = partial with { Freshness = partial.Freshness! with { LocalScanAt = null } };
                        _globalLocalStale = true;
                        PublishUnsafe(WithLocalStale(partial, true));
                    }
                    else
                    {
                        MarkStaleUnsafe();
                    }

                    return _published.Snapshot!;
                }
            }

            lock (_stateSync)
            {
                cancellationToken.ThrowIfCancellationRequested();
                ObjectDisposedException.ThrowIf(_disposed, this);
                if (epoch != _epoch) continue;
                var previous = _published.Snapshot;
                var pendingRepositories = PendingRepositories(built.Baselines);
                _local = built.Local is null
                    ? null
                    : PreservePendingRepositories(built.Local, _local, pendingRepositories);
                _baselines = built.Baselines;
                _scanFailures.Clear();
                _remoteRepos = built.RemoteRepos;
                _remoteError = built.RemoteError;
                _remoteFetchAt = built.RemoteFetchAt;
                var healthy = built.Local is not null && _coordinator?.WatcherHealthy == true;
                _needsRebuild = !healthy && _config.HasWorkspace;
                var now = _clock.GetUtcNow();
                _globalLocalStale = !healthy || (pendingRepositories.Count > 0
                    && _lastVerifiedAt != default && now - _lastVerifiedAt >= TimeSpan.FromSeconds(30));
                if (healthy && pendingRepositories.Count == 0) _lastVerifiedAt = now;
                var stale = _globalLocalStale || pendingRepositories.Count > 0;
                var snapshot = pendingRepositories.Count > 0 && _local is not null
                    ? CreateLocalSnapshot(_local, _remoteRepos, _remoteError, _remoteFetchAt)
                    : built.Snapshot;
                if (stale)
                {
                    snapshot = snapshot with
                    {
                        Freshness = snapshot.Freshness! with { LocalScanAt = previous?.Freshness?.LocalScanAt }
                    };
                }

                snapshot = WithLocalStale(
                    snapshot, stale, _globalLocalStale ? null : _scanFailures, previous, pendingRepositories);
                PublishUnsafe(snapshot);
                if (built.RemoteOutcome is not null) PublishRemoteOutcomeUnsafe(built.RemoteOutcome);
                HostLog.Info(
                    $"快照完成：source={snapshot.Source} components={snapshot.Components.Count} error={snapshot.Error ?? "<none>"}");
                return snapshot;
            }
        }
    }

    public void Dispose()
    {
        lock (_stateSync)
        {
            if (_disposed) return;
            _disposed = true;
            _publicationQueue.Clear();
            SnapshotPublished = null;
            RemoteSyncCompleted = null;
        }

        _lifetime.Cancel();
        lock (_coordinatorSync)
        {
            _coordinator?.Dispose();
            _coordinator = null;
        }
    }

    private async Task<BuiltSnapshot> BuildAsync(
        bool fetchRemote,
        Dictionary<string, WorktreeObservation> worktreesBefore,
        Dictionary<string, GitIgnoreObservation> ignoresBefore,
        IReadOnlyDictionary<string, RepositoryBaseline> previousBaselines,
        long epoch,
        CancellationToken cancellationToken)
    {
        if (!_config.HasWorkspace)
        {
            var reason = _config.LoadError ?? "未配置工作区根目录（config.json 的 workspaceRoot）";
            return BuiltSnapshot.Mock(BuildMock($"工作区未配置，当前为 Mock 数据：{reason}"));
        }

        var root = _config.WorkspaceRoot!;
        if (!Directory.Exists(root))
        {
            if (_local is not null) throw new IOException("工作区根目录不存在");
            return BuiltSnapshot.Mock(BuildMock($"工作区根目录不存在：{root}（当前为 Mock 数据）"));
        }

        var rootError = ValidateRoot(root);
        if (rootError is not null)
        {
            return BuiltSnapshot.Mock(BuildMock($"{rootError}（当前为 Mock 数据）"));
        }

        var local = await _scanner.ScanAsync(
            root, _config,
            async (paths, token) =>
            {
                var changedIgnores = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                CollectChangedGitIgnoreDependencies(paths, previousBaselines, new LocalGitFileCache(), changedIgnores);
                PublishPendingGitIgnoreChanges(epoch, changedIgnores);
                await CaptureWorktreeObservationsAsync(paths, worktreesBefore, token).ConfigureAwait(false);
                await CaptureGitIgnoreObservationsAsync(paths, previousBaselines, ignoresBefore, token)
                    .ConfigureAwait(false);
                CollectChangedGitIgnoreObservations(ignoresBefore, previousBaselines, changedIgnores);
                PublishPendingGitIgnoreChanges(epoch, changedIgnores);
            },
            cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        if (!local.Succeeded)
        {
            throw new LocalScanFailedException(local);
        }

        LogScanResult(local);
        var baselines = CreateBaselines(local.Repos, worktreesBefore, ignoresBefore);
        IReadOnlyList<GiteaRepo>? remoteRepos;
        string? remoteError;
        string? remoteFetchAt;
        RemoteSyncOutcome? remoteOutcome = null;
        lock (_stateSync)
        {
            remoteRepos = _remoteRepos;
            remoteError = _remoteError ?? _giteaInitError;
            remoteFetchAt = _remoteFetchAt;
        }

        if (fetchRemote && _gitea is not null)
        {
            try
            {
                remoteRepos = await _gitea.GetOrgReposAsync(cancellationToken).ConfigureAwait(false);
                remoteError = null;
                remoteFetchAt = _clock.GetUtcNow().ToString("O", CultureInfo.InvariantCulture);
                remoteOutcome = new RemoteSyncOutcome(RemoteSyncStatus.Success);
                HostLog.Info($"Gitea 组织仓库清单同步完成：{remoteRepos.Count} 仓");
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (GiteaApiException ex)
            {
                HostLog.Warn($"Gitea 只读同步失败：HTTP {ex.StatusCode}");
                remoteRepos = null;
                remoteError = ex.Message;
                remoteFetchAt = null;
                remoteOutcome = new RemoteSyncOutcome(
                    ex.StatusCode is 401 or 403 ? RemoteSyncStatus.AuthenticationFailure : RemoteSyncStatus.Failure,
                    ex.StatusCode > 0 ? ex.StatusCode : null);
            }
            catch (Exception ex)
            {
                HostLog.Warn($"Gitea 只读同步失败：{ex.GetType().Name}");
                remoteRepos = null;
                remoteError = $"Gitea 同步失败（{ex.GetType().Name}）：{ex.Message}";
                remoteFetchAt = null;
                remoteOutcome = new RemoteSyncOutcome(RemoteSyncStatus.Failure);
            }
        }
        else if (fetchRemote && _giteaInitError is not null)
        {
            remoteOutcome = new RemoteSyncOutcome(RemoteSyncStatus.Failure);
        }

        var snapshot = CreateLocalSnapshot(local, remoteRepos, remoteError, remoteFetchAt);
        return new BuiltSnapshot(snapshot, local, baselines, remoteRepos, remoteError, remoteFetchAt, remoteOutcome);
    }

    private void EnsureCoordinatorStarted()
    {
        if (!_config.HasWorkspace || _disposed) return;
        lock (_coordinatorSync)
        {
            if (_coordinator is not null || _disposed) return;
            var root = _config.WorkspaceRoot!;
            if (ValidateRoot(root) is not null) return;
            _coordinator = new LocalRefreshCoordinator(
                Path.TrimEndingDirectorySeparator(Path.GetFullPath(root)),
                MapEventToRepositories,
                RefreshLocalAsync,
                OnLocalFailure,
                CheckFreshness,
                _clock,
                _watcherFactory);
            _coordinator.Start();
        }
    }

    private async Task RefreshLocalAsync(LocalRefreshBatch batch, CancellationToken cancellationToken)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _lifetime.Token);
        await _refreshGate.WaitAsync(linked.Token).ConfigureAwait(false);
        try
        {
            LocalScanResult? local;
            Dictionary<string, RepositoryBaseline> baselines;
            IReadOnlyDictionary<string, RepositoryBaseline> previousBaselines;
            Dictionary<string, string> scanFailures;
            SnapshotDto? previous;
            long epoch;
            bool rebuild;
            bool verifyAll;
            lock (_stateSync)
            {
                if (_disposed) return;
                local = _local;
                previousBaselines = _baselines;
                baselines = new Dictionary<string, RepositoryBaseline>(previousBaselines, StringComparer.OrdinalIgnoreCase);
                scanFailures = new Dictionary<string, string>(_scanFailures, StringComparer.OrdinalIgnoreCase);
                previous = _published.Snapshot;
                epoch = _epoch;
                rebuild = _needsRebuild;
                verifyAll = batch.VerifyAll || (batch.VerifyWorktrees
                    && (_lastVerifiedAt == default || _globalLocalStale));
            }

            if (previous is null) return;
            if (local is null || rebuild)
            {
                await BuildAndStoreAsync(fetchRemote: false, linked.Token).ConfigureAwait(false);
                return;
            }

            var root = _config.WorkspaceRoot!;
            var changed = new HashSet<string>(batch.Paths, StringComparer.OrdinalIgnoreCase);
            var changedIgnores = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var gitFiles = new LocalGitFileCache();
            if (verifyAll) changed.UnionWith(scanFailures.Keys);
            IReadOnlyList<string> issues = local.Issues;
            if (batch.Discover)
            {
                var discovery = _scanner.Discover(root);
                if (!discovery.Succeeded) throw new IOException("工作区发现失败");
                issues = discovery.Issues;
                var found = new HashSet<string>(discovery.Repositories, StringComparer.OrdinalIgnoreCase);
                foreach (var path in found)
                {
                    if (!baselines.ContainsKey(path)) changed.Add(path);
                }

                foreach (var path in baselines.Keys)
                {
                    if (!found.Contains(path)) changed.Add(path);
                }
            }

            if (verifyAll || batch.VerifyWorktrees)
            {
                foreach (var baseline in baselines.Values)
                {
                    linked.Token.ThrowIfCancellationRequested();
                    var target = baseline.Target;
                    var gitIgnoreChanged = baseline.GitIgnore.Target.DependenciesChanged(
                        baseline.GitIgnore.Fingerprint, gitFiles);
                    if (gitIgnoreChanged) changedIgnores.Add(baseline.Entry.LocalPath);
                    if (baseline.NeedsRescan
                        || ((verifyAll || target.IsWorktree)
                            && (target.Read() != baseline.Fingerprint
                                || (target.IsWorktree
                                    && target.ReadWorktreeSupplement() != baseline.WorktreeFingerprint)))
                        || gitIgnoreChanged)
                    {
                        changed.Add(baseline.Entry.LocalPath);
                    }
                }
            }

            if (changed.Count > 0)
            {
                var previousLocal = local;
                var worktreesBefore = new Dictionary<string, WorktreeObservation>(StringComparer.OrdinalIgnoreCase);
                var ignoresBefore = new Dictionary<string, GitIgnoreObservation>(StringComparer.OrdinalIgnoreCase);
                CollectChangedGitIgnoreDependencies(changed, previousBaselines, gitFiles, changedIgnores);
                if (!PublishPendingGitIgnoreChanges(epoch, changedIgnores)) return;
                await CaptureWorktreeObservationsAsync(changed, worktreesBefore, linked.Token).ConfigureAwait(false);
                await CaptureGitIgnoreObservationsAsync(changed, previousBaselines, ignoresBefore, linked.Token)
                    .ConfigureAwait(false);
                CollectChangedGitIgnoreObservations(ignoresBefore, previousBaselines, changedIgnores);
                if (!PublishPendingGitIgnoreChanges(epoch, changedIgnores)) return;
                var scan = await _scanner.ScanDirectoriesAsync(root, _config, changed, linked.Token)
                    .ConfigureAwait(false);
                if (!scan.Succeeded && scan.FailedPaths.Count == 0) throw new IOException("增量仓库扫描失败");
                local = MergeScan(local, baselines, scanFailures, changed, scan, issues, worktreesBefore, ignoresBefore);
                MarkChangedWorktrees(baselines,
                    scan.Repos.Where(repo => repo.Facts.Error is null).Select(repo => repo.LocalPath),
                    worktreesBefore, previousBaselines);
                MarkChangedGitIgnores(baselines,
                    scan.Repos.Where(repo => repo.Facts.Error is null).Select(repo => repo.LocalPath),
                    ignoresBefore, previousBaselines);
                local = PreservePendingRepositories(local, previousLocal, PendingRepositories(baselines));
            }

            lock (_stateSync)
            {
                linked.Token.ThrowIfCancellationRequested();
                if (_disposed || epoch != _epoch) return;
                previous = _published.Snapshot ?? previous;
                var wasGlobalStale = _globalLocalStale;
                var now = _clock.GetUtcNow();
                var watcherHealthy = _coordinator?.WatcherHealthy == true;
                var pendingRepositories = PendingRepositories(baselines);
                var verified = verifyAll && watcherHealthy && scanFailures.Count == 0 && pendingRepositories.Count == 0;
                if (verified)
                {
                    _lastVerifiedAt = now;
                    _globalLocalStale = false;
                    foreach (var path in baselines.Keys.ToArray())
                    {
                        baselines[path] = baselines[path] with { LastSuccessAt = _lastVerifiedAt };
                    }
                }
                else if (!watcherHealthy || _lastVerifiedAt == default
                    || now - _lastVerifiedAt >= TimeSpan.FromSeconds(30))
                {
                    _globalLocalStale = true;
                }

                _local = local;
                _baselines = baselines;
                _scanFailures = scanFailures;
                if (changed.Count == 0
                    && !(verified && previous.Freshness?.LocalStale == true)
                    && (wasGlobalStale || !_globalLocalStale)) return;
                var snapshot = CreateLocalSnapshot(local, _remoteRepos, _remoteError, _remoteFetchAt);
                var stale = _globalLocalStale || scanFailures.Count > 0 || pendingRepositories.Count > 0;
                if (stale)
                {
                    snapshot = snapshot with
                    {
                        Freshness = snapshot.Freshness! with { LocalScanAt = previous.Freshness?.LocalScanAt }
                    };
                }

                PublishUnsafe(WithLocalStale(
                    snapshot, stale, _globalLocalStale ? null : scanFailures, previous, pendingRepositories));
            }
        }
        finally
        {
            _refreshGate.Release();
        }
    }

    private IReadOnlyCollection<string> MapEventToRepositories(string path)
    {
        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(_config.WorkspaceRoot!));
        var fullPath = Path.GetFullPath(path);
        var prefix = root + Path.DirectorySeparatorChar;
        if (!fullPath.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) return Array.Empty<string>();

        var relative = fullPath[prefix.Length..];
        var separator = relative.IndexOfAny(new[] { Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar });
        var first = separator < 0 ? relative : relative[..separator];
        var remainder = separator < 0 ? string.Empty : relative[(separator + 1)..];
        // Per-ref reflogs do not affect the scanned repository state.
        var reflogRefs = Path.Combine(".git", "logs", "refs");
        if (remainder.Equals(reflogRefs, StringComparison.OrdinalIgnoreCase)
            || remainder.StartsWith(reflogRefs + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
        {
            return Array.Empty<string>();
        }

        var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (RepoNameParser.TryParse(first, out _, out _)) paths.Add(Path.Combine(root, first));
        lock (_stateSync)
        {
            foreach (var baseline in _baselines.Values)
            {
                var target = baseline.Target;
                if (target.IsWorktree && (IsWithin(target.GitDirectory, fullPath)
                    || IsWithin(target.CommonDirectory, fullPath)))
                {
                    paths.Add(target.Repository);
                }
            }
        }

        return paths;
    }

    private static bool IsWithin(string root, string path)
    {
        var normalized = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        return path.Equals(normalized, StringComparison.OrdinalIgnoreCase)
            || path.StartsWith(normalized + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
    }

    private Dictionary<string, RepositoryBaseline> CreateBaselines(
        IReadOnlyList<LocalRepoEntry> repos,
        IReadOnlyDictionary<string, WorktreeObservation> observations,
        IReadOnlyDictionary<string, GitIgnoreObservation> ignoresBefore)
    {
        var result = new Dictionary<string, RepositoryBaseline>(StringComparer.OrdinalIgnoreCase);
        var gitFiles = new LocalGitFileCache();
        foreach (var repo in repos)
        {
            result[repo.LocalPath] = CreateBaseline(repo, observations, ignoresBefore, gitFiles);
        }

        return result;
    }

    private LocalScanResult MergeScan(
        LocalScanResult local,
        Dictionary<string, RepositoryBaseline> baselines,
        Dictionary<string, string> scanFailures,
        IReadOnlyCollection<string> changed,
        LocalScanResult scan,
        IReadOnlyList<string> issues,
        IReadOnlyDictionary<string, WorktreeObservation> observations,
        IReadOnlyDictionary<string, GitIgnoreObservation> ignoresBefore)
    {
        var failed = new HashSet<string>(scan.FailedPaths, StringComparer.OrdinalIgnoreCase);
        var entries = local.Repos.ToDictionary(repo => repo.LocalPath, StringComparer.OrdinalIgnoreCase);
        var gitFiles = new LocalGitFileCache();
        foreach (var path in changed)
        {
            if (failed.Contains(path)) continue;
            baselines.Remove(path);
            entries.Remove(path);
            scanFailures.Remove(path);
        }

        foreach (var repo in scan.Repos)
        {
            if (failed.Contains(repo.LocalPath))
            {
                scanFailures[repo.LocalPath] = repo.Facts.Error ?? "本地仓库扫描失败";
                entries.TryAdd(repo.LocalPath, repo);
                continue;
            }

            entries[repo.LocalPath] = repo;
            baselines[repo.LocalPath] = CreateBaseline(repo, observations, ignoresBefore, gitFiles);
        }

        foreach (var path in failed)
        {
            if (scanFailures.ContainsKey(path)) continue;
            const string error = "本地仓库目录读取失败";
            scanFailures[path] = error;
            var name = Path.GetFileName(path);
            if (!entries.ContainsKey(path) && RepoNameParser.TryParse(name, out var componentId, out var repoType))
            {
                entries[path] = new LocalRepoEntry(name, componentId, repoType, path, RepoFacts.Failed(error, path));
            }
        }

        return new LocalScanResult(
            entries.Values.OrderBy(item => item.FullName, StringComparer.OrdinalIgnoreCase)
                .ThenBy(item => item.FullName, StringComparer.Ordinal).ToArray(),
            issues.Concat(scan.Issues).Distinct(StringComparer.Ordinal).ToArray());
    }

    private RepositoryBaseline CreateBaseline(
        LocalRepoEntry repo,
        IReadOnlyDictionary<string, WorktreeObservation> observations,
        IReadOnlyDictionary<string, GitIgnoreObservation> ignoresBefore,
        LocalGitFileCache gitFiles)
    {
        var target = observations.TryGetValue(repo.LocalPath, out var observation)
            ? observation.Target.RefreshWorktreeMetadata()
            : LocalFingerprintTarget.Create(repo.LocalPath, repo.Facts);
        if (!ignoresBefore.TryGetValue(repo.LocalPath, out var ignore))
            throw new IOException("Git ignore dependencies were not verified before scanning.");
        return new RepositoryBaseline(
            repo, target, target.Read(),
            target.IsWorktree ? target.ReadWorktreeSupplement() : null,
            new GitIgnoreObservation(ignore.Target, ignore.Target.Read(gitFiles)),
            _clock.GetUtcNow(), false);
    }

    private static void CollectChangedGitIgnoreDependencies(
        IEnumerable<string> paths,
        IReadOnlyDictionary<string, RepositoryBaseline> previousBaselines,
        LocalGitFileCache gitFiles,
        HashSet<string> changed)
    {
        foreach (var path in paths)
        {
            if (previousBaselines.TryGetValue(path, out var previous)
                && previous.GitIgnore.Target.DependenciesChanged(previous.GitIgnore.Fingerprint, gitFiles))
            {
                changed.Add(path);
            }
        }
    }

    private static void CollectChangedGitIgnoreObservations(
        IReadOnlyDictionary<string, GitIgnoreObservation> observations,
        IReadOnlyDictionary<string, RepositoryBaseline> previousBaselines,
        HashSet<string> changed)
    {
        foreach (var (path, observation) in observations)
        {
            if (previousBaselines.TryGetValue(path, out var previous)
                && (!observation.Target.SamePaths(previous.GitIgnore.Target)
                    || !observation.Fingerprint.SameAs(previous.GitIgnore.Fingerprint)))
            {
                changed.Add(path);
            }
        }
    }

    private bool PublishPendingGitIgnoreChanges(long epoch, IReadOnlySet<string> changed)
    {
        if (changed.Count == 0) return true;
        lock (_stateSync)
        {
            if (_disposed || epoch != _epoch) return false;
            var baselines = new Dictionary<string, RepositoryBaseline>(_baselines, StringComparer.OrdinalIgnoreCase);
            var added = false;
            foreach (var path in changed)
            {
                if (baselines.TryGetValue(path, out var baseline) && !baseline.NeedsRescan)
                {
                    baselines[path] = baseline with { NeedsRescan = true };
                    added = true;
                }
            }
            if (!added) return true;
            _baselines = baselines;
            var previous = _published.Snapshot;
            if (previous is not null)
            {
                PublishUnsafe(WithLocalStale(
                    previous with { GeneratedAt = NewTimestamp() }, true,
                    _globalLocalStale ? null : _scanFailures, previous, PendingRepositories(baselines)));
            }
            return true;
        }
    }

    private async Task CaptureGitIgnoreObservationsAsync(
        IReadOnlyCollection<string> paths,
        IReadOnlyDictionary<string, RepositoryBaseline> previousBaselines,
        Dictionary<string, GitIgnoreObservation> observations,
        CancellationToken cancellationToken)
    {
        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(_config.WorkspaceRoot!));
        var captured = new ConcurrentDictionary<string, GitIgnoreObservation>(StringComparer.OrdinalIgnoreCase);
        var gitFiles = new LocalGitFileCache();
        await Parallel.ForEachAsync(
            paths,
            new ParallelOptions { MaxDegreeOfParallelism = 8, CancellationToken = cancellationToken },
            async (path, token) =>
            {
                var fullPath = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
                if (!string.Equals(Path.GetDirectoryName(fullPath), root, StringComparison.OrdinalIgnoreCase)
                    || !Directory.Exists(fullPath))
                    return;
                var dotGit = Path.Combine(fullPath, ".git");
                if (!Directory.Exists(dotGit) && !File.Exists(dotGit)) return;
                if ((File.GetAttributes(fullPath) & FileAttributes.ReparsePoint) != 0) return;

                var target = LocalFingerprintTarget.Create(fullPath);
                LocalGitIgnoreTarget ignoreTarget;
                if (previousBaselines.TryGetValue(fullPath, out var previous)
                    && !(previous.GitIgnore.Target.HasConditionalIncludes && previous.NeedsRescan)
                    && string.Equals(previous.Target.GitDirectory, target.GitDirectory, StringComparison.OrdinalIgnoreCase)
                    && string.Equals(previous.Target.CommonDirectory, target.CommonDirectory, StringComparison.OrdinalIgnoreCase)
                    && previous.Fingerprint.Head == FileStamp.ReadFile(Path.Combine(target.GitDirectory, "HEAD"))
                    && !previous.GitIgnore.Target.ConfigurationChanged(previous.GitIgnore.Fingerprint, gitFiles))
                {
                    ignoreTarget = previous.GitIgnore.Target;
                }
                else
                {
                    ignoreTarget = await _gitIgnoreDependencies.ResolveAsync(fullPath, target, token)
                        .ConfigureAwait(false);
                }

                captured[fullPath] = new GitIgnoreObservation(ignoreTarget, ignoreTarget.Read(gitFiles));
            }).ConfigureAwait(false);

        foreach (var (path, observation) in captured)
        {
            observations[path] = observation;
        }
    }

    private async Task CaptureWorktreeObservationsAsync(
        IReadOnlyCollection<string> paths,
        Dictionary<string, WorktreeObservation> observations,
        CancellationToken cancellationToken)
    {
        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(_config.WorkspaceRoot!));
        var captured = new ConcurrentDictionary<string, WorktreeObservation>(StringComparer.OrdinalIgnoreCase);
        await Parallel.ForEachAsync(
            paths,
            new ParallelOptions { MaxDegreeOfParallelism = 8, CancellationToken = cancellationToken },
            async (path, token) =>
            {
                var fullPath = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
                if (!string.Equals(Path.GetDirectoryName(fullPath), root, StringComparison.OrdinalIgnoreCase)
                    || !Directory.Exists(fullPath))
                {
                    return;
                }

                try
                {
                    if ((File.GetAttributes(fullPath) & FileAttributes.ReparsePoint) != 0
                        || !File.Exists(Path.Combine(fullPath, ".git")))
                    {
                        return;
                    }

                    var target = await _scanner.CreateWorktreeFingerprintTargetAsync(fullPath, token)
                        .ConfigureAwait(false);
                    if (target?.IsWorktree == true)
                    {
                        captured[fullPath] = new WorktreeObservation(
                            target, target.Read(), target.ReadWorktreeSupplement());
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    // The scanner reports the affected directory; do not treat it as verified here.
                }
            }).ConfigureAwait(false);

        foreach (var (path, observation) in captured)
        {
            observations[path] = observation;
        }
    }

    private static void MarkChangedWorktrees(
        Dictionary<string, RepositoryBaseline> baselines,
        IEnumerable<string> scannedPaths,
        IReadOnlyDictionary<string, WorktreeObservation> before,
        IReadOnlyDictionary<string, RepositoryBaseline> previousBaselines)
    {
        foreach (var path in scannedPaths)
        {
            if (!baselines.TryGetValue(path, out var baseline) || !baseline.Target.IsWorktree) continue;
            var target = baseline.Target;
            var changed = !before.TryGetValue(path, out var observation)
                || !string.Equals(observation.Target.GitDirectory, target.GitDirectory, StringComparison.OrdinalIgnoreCase)
                || !string.Equals(observation.Target.CommonDirectory, target.CommonDirectory, StringComparison.OrdinalIgnoreCase)
                || !string.Equals(observation.Target.HeadRef, target.HeadRef, StringComparison.OrdinalIgnoreCase)
                || !string.Equals(observation.Target.UpstreamRef, target.UpstreamRef, StringComparison.OrdinalIgnoreCase)
                || observation.Fingerprint != baseline.Fingerprint
                || observation.Supplement != baseline.WorktreeFingerprint;
            baselines[path] = baseline with
            {
                NeedsRescan = changed,
                LastSuccessAt = changed
                    ? previousBaselines.TryGetValue(path, out var previous) ? previous.LastSuccessAt : default
                    : baseline.LastSuccessAt
            };
        }
    }

    private static void MarkChangedGitIgnores(
        Dictionary<string, RepositoryBaseline> baselines,
        IEnumerable<string> scannedPaths,
        IReadOnlyDictionary<string, GitIgnoreObservation> before,
        IReadOnlyDictionary<string, RepositoryBaseline> previousBaselines)
    {
        foreach (var path in scannedPaths)
        {
            if (!baselines.TryGetValue(path, out var baseline)) continue;
            var hasPrevious = previousBaselines.TryGetValue(path, out var previous);
            var conditionalBranchChanged = hasPrevious && baseline.GitIgnore.Target.HasConditionalIncludes
                && ReferenceEquals(baseline.GitIgnore.Target, previous!.GitIgnore.Target)
                && !string.Equals(
                    baseline.Entry.Facts.Branch, previous.Entry.Facts.Branch, StringComparison.Ordinal);
            var changed = baseline.NeedsRescan
                || conditionalBranchChanged
                || !before.TryGetValue(path, out var observation)
                || !observation.Target.SamePaths(baseline.GitIgnore.Target)
                || !observation.Fingerprint.SameAs(baseline.GitIgnore.Fingerprint);
            baselines[path] = baseline with
            {
                NeedsRescan = changed,
                LastSuccessAt = changed
                    ? hasPrevious ? previous!.LastSuccessAt : default
                    : baseline.LastSuccessAt
            };
        }
    }

    private static HashSet<string> PendingRepositories(IReadOnlyDictionary<string, RepositoryBaseline> baselines) =>
        baselines.Where(entry => entry.Value.NeedsRescan)
            .Select(entry => entry.Key)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

    private static LocalScanResult PreservePendingRepositories(
        LocalScanResult current, LocalScanResult? previous, IReadOnlySet<string> pendingRepositories)
    {
        if (previous is null || pendingRepositories.Count == 0) return current;
        var previousRepos = previous.Repos.ToDictionary(repo => repo.LocalPath, StringComparer.OrdinalIgnoreCase);
        return current with
        {
            Repos = current.Repos.Select(repo =>
                pendingRepositories.Contains(repo.LocalPath) && previousRepos.TryGetValue(repo.LocalPath, out var old)
                    ? old : repo).ToArray()
        };
    }

    private SnapshotDto CreateLocalSnapshot(
        LocalScanResult local,
        IReadOnlyList<GiteaRepo>? remoteRepos,
        string? remoteError,
        string? remoteFetchAt)
    {
        var root = _config.WorkspaceRoot!;
        var snapshot = remoteRepos is null
            ? CreateSnapshot("local", root, remoteError, AssembleLocal(local))
            : CreateSnapshot("local+gitea", root, remoteError, AssembleWithRemote(local, remoteRepos, root));
        return snapshot with
        {
            Freshness = snapshot.Freshness! with
            {
                RemoteFetchAt = remoteFetchAt,
                RemoteStale = remoteRepos is null
            }
        };
    }

    private void OnLocalFailure(Exception error)
    {
        lock (_stateSync)
        {
            if (_disposed) return;
            _epoch++;
            _needsRebuild = true;
            MarkStaleUnsafe();
        }

        HostLog.Warn($"本地刷新失败：{error.GetType().Name}");
    }

    private void CheckFreshness()
    {
        lock (_stateSync)
        {
            if (_disposed || _local is null || _lastVerifiedAt == default) return;
            if (_clock.GetUtcNow() - _lastVerifiedAt >= TimeSpan.FromSeconds(30)) MarkStaleUnsafe();
        }
    }

    private void MarkStaleUnsafe(bool forcePublish = false)
    {
        var snapshot = _published.Snapshot;
        var wasGlobalStale = _globalLocalStale;
        _globalLocalStale = true;
        if (snapshot is null || (!forcePublish
            && (snapshot.Freshness is null || (snapshot.Freshness.LocalStale && wasGlobalStale)))) return;
        PublishUnsafe(WithLocalStale(snapshot with { GeneratedAt = NewTimestamp() }, true));
    }

    private SnapshotDto WithLocalStale(
        SnapshotDto snapshot,
        bool stale,
        IReadOnlyDictionary<string, string>? failures = null,
        SnapshotDto? previousSnapshot = null,
        IReadOnlySet<string>? pendingRepositories = null)
    {
        if (snapshot.Freshness is null) return snapshot;
        IReadOnlyList<ComponentDto> components = snapshot.Components;
        if (stale && _local is not null && snapshot.Source != "mock")
        {
            var staleLocal = _local with
            {
                Repos = _local.Repos.Select(repo =>
                {
                    string? error = null;
                    var failed = failures?.TryGetValue(repo.LocalPath, out error) == true;
                    return failures is null || failed || pendingRepositories?.Contains(repo.LocalPath) == true
                        ? repo with { Facts = repo.Facts with { Stale = true, Error = failed ? error : repo.Facts.Error } }
                        : repo;
                }).ToArray()
            };
            var assembled = _remoteRepos is null
                ? AssembleLocal(staleLocal)
                : AssembleWithRemote(staleLocal, _remoteRepos, _config.WorkspaceRoot!);
            var previous = SnapshotIndex.Build(previousSnapshot ?? snapshot);
            components = assembled.Select(component => component with
            {
                Repos = component.Repos.Select(repo =>
                    (failures is null || (repo.LocalPath is not null
                        && (failures.ContainsKey(repo.LocalPath) || pendingRepositories?.Contains(repo.LocalPath) == true)))
                        && previous.TryGetRepo(component.ComponentId, repo.RepoType, out var old)
                        ? repo with { CalcAt = old.Repo.CalcAt, LastCommit = old.Repo.LastCommit, Ci = old.Repo.Ci }
                        : repo).ToArray()
            }).ToArray();
        }

        return snapshot with
        {
            Components = components,
            Freshness = snapshot.Freshness with { LocalStale = stale }
        };
    }

    private void PublishUnsafe(SnapshotDto snapshot)
    {
        Volatile.Write(ref _published, new PublishedSnapshot(snapshot, SnapshotIndex.Build(snapshot)));
        var handlers = SnapshotPublished;
        if (handlers is not null)
        {
            QueuePublicationUnsafe(() => NotifySnapshotSubscribers(handlers, snapshot));
        }
    }

    private void PublishRemoteOutcomeUnsafe(RemoteSyncOutcome outcome)
    {
        var handlers = RemoteSyncCompleted;
        if (handlers is not null)
        {
            QueuePublicationUnsafe(() => NotifyRemoteSubscribers(handlers, outcome));
        }
    }

    private void QueuePublicationUnsafe(Action notification)
    {
        _publicationQueue.Enqueue(notification);
        if (_publicationWorkerRunning) return;
        _publicationWorkerRunning = true;
        ThreadPool.QueueUserWorkItem(
            static owner => owner.DrainPublications(), this, preferLocal: false);
    }

    private void DrainPublications()
    {
        while (true)
        {
            Action notification;
            lock (_stateSync)
            {
                if (_disposed || !_publicationQueue.TryDequeue(out notification!))
                {
                    _publicationWorkerRunning = false;
                    return;
                }
            }

            notification();
        }
    }

    private void NotifySnapshotSubscribers(Action<SnapshotDto> handlers, SnapshotDto snapshot)
    {
        foreach (Action<SnapshotDto> handler in handlers.GetInvocationList())
        {
            if (Volatile.Read(ref _disposed)) return;
            if (SnapshotPublished?.GetInvocationList().Contains(handler) != true) continue;
            try { handler(snapshot); }
            catch (Exception ex) { HostLog.Warn($"快照通知失败（{ex.GetType().Name}）"); }
        }
    }

    private void NotifyRemoteSubscribers(Action<RemoteSyncOutcome> handlers, RemoteSyncOutcome outcome)
    {
        foreach (Action<RemoteSyncOutcome> handler in handlers.GetInvocationList())
        {
            if (Volatile.Read(ref _disposed)) return;
            if (RemoteSyncCompleted?.GetInvocationList().Contains(handler) != true) continue;
            try { handler(outcome); }
            catch (Exception ex) { HostLog.Warn($"远端同步通知失败（{ex.GetType().Name}）"); }
        }
    }

    private sealed record PublishedSnapshot(SnapshotDto? Snapshot, SnapshotIndex Index);
    private sealed class LocalScanFailedException(LocalScanResult partial) : IOException("一个或多个本地仓库扫描失败")
    {
        public LocalScanResult Partial { get; } = partial;
    }

    private sealed record RepositoryBaseline(
        LocalRepoEntry Entry,
        LocalFingerprintTarget Target,
        LocalFingerprint Fingerprint,
        LocalWorktreeFingerprint? WorktreeFingerprint,
        GitIgnoreObservation GitIgnore,
        DateTimeOffset LastSuccessAt,
        bool NeedsRescan);
    private sealed record WorktreeObservation(
        LocalFingerprintTarget Target, LocalFingerprint Fingerprint, LocalWorktreeFingerprint Supplement);
    private sealed record GitIgnoreObservation(LocalGitIgnoreTarget Target, LocalGitIgnoreFingerprint Fingerprint);
    private sealed record BuiltSnapshot(
        SnapshotDto Snapshot,
        LocalScanResult? Local,
        Dictionary<string, RepositoryBaseline> Baselines,
        IReadOnlyList<GiteaRepo>? RemoteRepos,
        string? RemoteError,
        string? RemoteFetchAt,
        RemoteSyncOutcome? RemoteOutcome)
    {
        public static BuiltSnapshot Mock(SnapshotDto snapshot) =>
            new(snapshot, null, new Dictionary<string, RepositoryBaseline>(StringComparer.OrdinalIgnoreCase),
                null, null, null, null);
    }

    private static void LogScanResult(LocalScanResult local)
    {
        HostLog.Info($"本地扫描完成：识别 {local.Repos.Count} 仓，问题 {local.Issues.Count} 条");
        foreach (var issue in local.Issues.Take(20))
        {
            HostLog.Warn($"扫描问题：{issue}");
        }

        if (local.Issues.Count > 20)
        {
            HostLog.Warn($"扫描问题其余 {local.Issues.Count - 20} 条已省略（写入诊断包时全量导出）");
        }
    }

    private static IReadOnlyList<ComponentDto> AssembleLocal(LocalScanResult local)
    {
        var inputs = local.Repos
            .Select(repo => new RepoInput(repo.ComponentId, repo.RepoType, repo.Facts))
            .ToList();

        // 远程未就绪：不判 MISSING/INVALID；不完整组件由 ComponentAssembler 按 H-01 记 UNKNOWN + incomplete。
        return ComponentAssembler.Assemble(
            inputs,
            new ComponentAssemblyOptions { RemoteKnown = false });
    }

    private static IReadOnlyList<ComponentDto> AssembleWithRemote(
        LocalScanResult local,
        IReadOnlyList<GiteaRepo> remoteRepos,
        string workspaceRoot)
    {
        var remoteGroups = new Dictionary<string, Dictionary<RepoType, List<GiteaRepo>>>(StringComparer.OrdinalIgnoreCase);
        var remoteNames = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var unboundRemote = 0;

        foreach (var repo in remoteRepos)
        {
            if (!RepoNameParser.TryParse(repo.Name, out var componentId, out var repoType))
            {
                // §6.1：解析失败必须暴露，禁止静默丢弃（M1 写日志；未绑定清单 UI 归 M1 前端/后续）。
                unboundRemote++;
                HostLog.Warn($"未绑定远程仓库（命名不符合 SRS §6.1）：{repo.FullName}");
                continue;
            }

            if (!remoteGroups.TryGetValue(componentId, out var byType))
            {
                byType = new Dictionary<RepoType, List<GiteaRepo>>();
                remoteGroups[componentId] = byType;
                remoteNames[componentId] = componentId;
            }

            if (!byType.TryGetValue(repoType, out var list))
            {
                list = new List<GiteaRepo>();
                byType[repoType] = list;
            }

            list.Add(repo);
        }

        if (unboundRemote > 0)
        {
            HostLog.Warn($"远程未绑定仓库共 {unboundRemote} 个（组件绑定只处理可解析仓库）");
        }

        var localGroups = new Dictionary<string, List<LocalRepoEntry>>(StringComparer.OrdinalIgnoreCase);
        foreach (var repo in local.Repos)
        {
            if (!localGroups.TryGetValue(repo.ComponentId, out var list))
            {
                list = new List<LocalRepoEntry>();
                localGroups[repo.ComponentId] = list;
            }

            list.Add(repo);
        }

        var componentKeys = new HashSet<string>(remoteGroups.Keys, StringComparer.OrdinalIgnoreCase);
        componentKeys.UnionWith(localGroups.Keys);

        var inputs = new List<RepoInput>();
        var ambiguous = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var key in componentKeys.OrderBy(k => k, StringComparer.Ordinal))
        {
            var componentId = remoteNames.TryGetValue(key, out var canonical)
                ? canonical
                : localGroups[key][0].ComponentId;

            var localByType = localGroups.TryGetValue(key, out var localList)
                ? localList.GroupBy(r => r.RepoType).ToDictionary(g => g.Key, g => g.First())
                : new Dictionary<RepoType, LocalRepoEntry>();

            if (!remoteGroups.TryGetValue(key, out var remoteByType))
            {
                // 远程清单里没有该组件任何仓：本地仓标 remote_gone（远程已删除），不得假绿。
                foreach (var localRepo in localList ?? new List<LocalRepoEntry>())
                {
                    inputs.Add(new RepoInput(
                        componentId,
                        localRepo.RepoType,
                        localRepo.Facts with { RemoteGone = true }));
                }

                continue;
            }

            foreach (var repoType in new[] { RepoType.Design, RepoType.Impl, RepoType.Mil, RepoType.Sil })
            {
                remoteByType.TryGetValue(repoType, out var remoteList);

                if (remoteList is { Count: > 1 })
                {
                    // 远程同组件同类型 >1 仓 → AMBIGUOUS（BINDING_ERROR, severity=1）。
                    ambiguous.Add(componentId);
                }

                if (remoteList is null || remoteList.Count == 0)
                {
                    if (localByType.TryGetValue(repoType, out var orphan))
                    {
                        inputs.Add(new RepoInput(componentId, repoType, orphan.Facts with { RemoteGone = true }));
                    }

                    continue;
                }

                if (localByType.TryGetValue(repoType, out var localRepo))
                {
                    inputs.Add(new RepoInput(componentId, repoType, localRepo.Facts));
                }
                else
                {
                    // 远程有仓、本地无克隆 → 单仓 MISSING（组件聚合按 §7.4 MISSING，不是缺仓 BINDING_ERROR）。
                    var expectedPath = Path.Combine(workspaceRoot, remoteList[0].Name);
                    inputs.Add(new RepoInput(componentId, repoType, RepoFacts.Missing(expectedPath)));
                }
            }
        }

        return ComponentAssembler.Assemble(
            inputs,
            new ComponentAssemblyOptions
            {
                RemoteKnown = true,
                AmbiguousComponentIds = ambiguous
            });
    }

    private static string? ValidateRoot(string root)
    {
        string fullPath;
        try
        {
            fullPath = Path.GetFullPath(root);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return $"工作区根目录路径非法：{root}";
        }

        var pathRoot = Path.GetPathRoot(fullPath);
        if (pathRoot is not null && PathEquals(fullPath, pathRoot))
        {
            return $"工作区根目录不能是盘符根（{fullPath}）";
        }

        var userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (!string.IsNullOrEmpty(userProfile) && PathEquals(fullPath, userProfile))
        {
            return $"工作区根目录不能是用户目录根（{fullPath}）";
        }

        return null;
    }

    private static bool PathEquals(string left, string right) =>
        string.Equals(
            Path.TrimEndingDirectorySeparator(left),
            Path.TrimEndingDirectorySeparator(right),
            StringComparison.OrdinalIgnoreCase);

    private SnapshotDto CreateSnapshot(
        string source,
        string? workspaceRoot,
        string? error,
        IReadOnlyList<ComponentDto> components)
    {
        var generatedAt = NewTimestamp();
        var repoCount = components.Sum(component => component.Repos.Count);
        var missingRepos = components.Sum(component => component.Repos.Count(repo => !repo.IsLocal));

        return new SnapshotDto(
            Source: source,
            WorkspaceRoot: workspaceRoot,
            Error: error,
            GeneratedAt: generatedAt,
            Components: components,
            Counts: new CountsDto(components.Count, repoCount, missingRepos),
            Freshness: new FreshnessDto(
                LocalScanAt: generatedAt,
                RemoteFetchAt: source == "local+gitea" ? generatedAt : null,
                LocalStale: false,
                RemoteStale: source != "local+gitea"),
            Capabilities: new CapabilitiesDto(
                FileTree: true,
                WorkspaceTree: true,
                OpenPath: true,
                RepoActions: true, // M2：单仓操作已接入
                Ci: false),
            Owner: _config.GiteaOrg,
            GiteaBaseUrl: _config.GiteaBaseUrl);
    }

    private string NewTimestamp()
    {
        lock (_stateSync)
        {
            var ticks = Math.Max(_clock.GetUtcNow().UtcDateTime.Ticks, _lastGeneratedTicks + 1);
            _lastGeneratedTicks = ticks;
            return new DateTime(ticks, DateTimeKind.Utc).ToString("O", CultureInfo.InvariantCulture);
        }
    }

    /// <summary>未配置/根目录不可用时的 Mock 快照（Source=mock + Error 说明），保证 UI 七态可渲染。</summary>
    private SnapshotDto BuildMock(string error)
    {
        var inputs = new List<RepoInput>();

        static RepoFacts BranchFacts(string branch, int ahead = 0, int behind = 0, bool dirty = false) => new()
        {
            HeadKind = HeadKind.Branch,
            Branch = branch,
            HeadSha = new string('0', 40),
            UpstreamConfigured = true,
            UpstreamRef = $"refs/remotes/origin/{branch}",
            Ahead = ahead,
            Behind = behind,
            DirtyTracked = dirty,
            DirtyCount = dirty ? 2 : 0
        };

        static RepoFacts DetachedTagFacts(string tag) => new()
        {
            HeadKind = HeadKind.DetachedTag,
            HeadSha = new string('1', 40),
            TagsAtHead = new[] { tag },
            LocalTags = new[] { tag }
        };

        // 1) 同步 + 脏 + 落后 → BEHIND
        inputs.Add(new RepoInput("MOCK_CF1001_ChanganSigProcgBascFct", RepoType.Design, BranchFacts("main")));
        inputs.Add(new RepoInput("MOCK_CF1001_ChanganSigProcgBascFct", RepoType.Impl, BranchFacts("main", dirty: true)));
        inputs.Add(new RepoInput("MOCK_CF1001_ChanganSigProcgBascFct", RepoType.Mil, BranchFacts("main", behind: 2)));
        inputs.Add(new RepoInput("MOCK_CF1001_ChanganSigProcgBascFct", RepoType.Sil, BranchFacts("main")));

        // 2) 本地缺 SIL 克隆 → MISSING
        inputs.Add(new RepoInput("MOCK_CF1002_AebDemoComponent", RepoType.Design, BranchFacts("develop")));
        inputs.Add(new RepoInput("MOCK_CF1002_AebDemoComponent", RepoType.Impl, BranchFacts("develop")));
        inputs.Add(new RepoInput("MOCK_CF1002_AebDemoComponent", RepoType.Mil, BranchFacts("develop")));
        inputs.Add(new RepoInput(
            "MOCK_CF1002_AebDemoComponent",
            RepoType.Sil,
            RepoFacts.Missing(@"C:\Mock\workspace\MOCK_CF1002_AebDemoComponent_SIL")));

        // 3) 四仓同一 tag 检出 → DETACHED
        foreach (var repoType in new[] { RepoType.Design, RepoType.Impl, RepoType.Mil, RepoType.Sil })
        {
            inputs.Add(new RepoInput("MOCK_CF1003_VehicleDynamics", repoType, DetachedTagFacts("v1.0")));
        }

        var components = ComponentAssembler.Assemble(
            inputs,
            new ComponentAssemblyOptions { RemoteKnown = true });

        return CreateSnapshot("mock", workspaceRoot: null, error: error, components: components);
    }
}
