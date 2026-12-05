using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace MbdGitTool.Host.Services;

internal interface ILocalWorkspaceWatcher : IDisposable
{
    event Action<string>? Changed;
    event Action<Exception>? Error;
    void Start();
}

internal sealed record LocalRefreshBatch(
    IReadOnlyCollection<string> Paths,
    bool Discover,
    bool VerifyAll,
    bool VerifyWorktrees,
    bool Rebuild,
    bool RepairWatcher);

internal sealed class LocalRefreshCoordinator : IDisposable
{
    private static readonly TimeSpan CoalesceDelay = TimeSpan.FromMilliseconds(200);
    private static readonly TimeSpan FingerprintInterval = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan WorktreeInterval = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan DiscoveryInterval = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan WatcherRetryInterval = TimeSpan.FromSeconds(5);

    private readonly string _root;
    private readonly Func<string, IReadOnlyCollection<string>> _mapPath;
    private readonly Func<LocalRefreshBatch, CancellationToken, Task> _refresh;
    private readonly Action<Exception> _onFailure;
    private readonly Action _checkFreshness;
    private readonly Func<string, ILocalWorkspaceWatcher> _watcherFactory;
    private readonly TimeProvider _clock;
    private readonly CancellationTokenSource _stop = new();
    private readonly SemaphoreSlim _signal = new(0, 1);
    private readonly object _pendingSync = new();
    private readonly object _watcherSync = new();
    private readonly HashSet<string> _paths = new(StringComparer.OrdinalIgnoreCase);
    private Task _worker = Task.CompletedTask;
    private Task _ticker = Task.CompletedTask;
    private ILocalWorkspaceWatcher? _watcher;
    private bool _discover;
    private bool _verifyAll;
    private bool _verifyWorktrees;
    private bool _rebuild;
    private bool _repairWatcher;
    private bool _signaled;
    private int _started;
    private int _disposed;
    private int _watcherHealthy;

    public LocalRefreshCoordinator(
        string root,
        Func<string, IReadOnlyCollection<string>> mapPath,
        Func<LocalRefreshBatch, CancellationToken, Task> refresh,
        Action<Exception> onFailure,
        Action checkFreshness,
        TimeProvider clock,
        Func<string, ILocalWorkspaceWatcher>? watcherFactory = null)
    {
        _root = root;
        _mapPath = mapPath;
        _refresh = refresh;
        _onFailure = onFailure;
        _checkFreshness = checkFreshness;
        _clock = clock;
        _watcherFactory = watcherFactory ?? (path => new FileSystemWorkspaceWatcher(path));
    }

    public bool WatcherHealthy => Volatile.Read(ref _watcherHealthy) != 0;

    public void Start()
    {
        if (Interlocked.Exchange(ref _started, 1) != 0)
        {
            return;
        }

        _worker = Task.Run(ProcessAsync);
        _ticker = Task.Run(TickAsync);
        if (!TryRestartWatcher(out var error) && error is not null)
        {
            WatcherFailed(error);
        }
    }

    public void RequestRebuild()
    {
        lock (_pendingSync)
        {
            if (Volatile.Read(ref _disposed) != 0) return;
            _rebuild = true;
            SignalUnsafe();
        }
    }

    private void OnChanged(string path)
    {
        if (Volatile.Read(ref _disposed) != 0) return;
        try
        {
            var mapped = _mapPath(path);
            lock (_pendingSync)
            {
                if (Volatile.Read(ref _disposed) != 0) return;
                foreach (var repository in mapped)
                {
                    _paths.Add(repository);
                }

                if (mapped.Count > 0) SignalUnsafe();
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            WatcherFailed(ex);
        }
    }

    private void WatcherFailed(Exception error)
    {
        if (Volatile.Read(ref _disposed) != 0) return;
        Volatile.Write(ref _watcherHealthy, 0);
        _onFailure(error);
        lock (_pendingSync)
        {
            if (Volatile.Read(ref _disposed) != 0) return;
            _repairWatcher = true;
            _rebuild = true;
            SignalUnsafe();
        }
    }

    private async Task ProcessAsync()
    {
        var token = _stop.Token;
        try
        {
            while (true)
            {
                await _signal.WaitAsync(token).ConfigureAwait(false);
                await Task.Delay(CoalesceDelay, token).ConfigureAwait(false);
                LocalRefreshBatch batch;
                lock (_pendingSync)
                {
                    batch = new LocalRefreshBatch(
                        new List<string>(_paths), _discover, _verifyAll,
                        _verifyWorktrees, _rebuild, _repairWatcher);
                    _paths.Clear();
                    _discover = _verifyAll = _verifyWorktrees = _rebuild = _repairWatcher = _signaled = false;
                }

                if (batch.RepairWatcher && !TryRestartWatcher(out var error))
                {
                    if (error is not null) _onFailure(error);
                    continue;
                }

                try
                {
                    await _refresh(batch, token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    _onFailure(ex);
                }
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
        }
    }

    private async Task TickAsync()
    {
        var token = _stop.Token;
        var now = _clock.GetUtcNow();
        var nextFingerprint = now + FingerprintInterval;
        var nextWorktree = now + WorktreeInterval;
        var nextDiscovery = now + DiscoveryInterval;
        var nextRepair = now + WatcherRetryInterval;
        try
        {
            while (true)
            {
                await Task.Delay(TimeSpan.FromSeconds(1), token).ConfigureAwait(false);
                _checkFreshness();
                now = _clock.GetUtcNow();
                lock (_pendingSync)
                {
                    if (!WatcherHealthy && now >= nextRepair)
                    {
                        _repairWatcher = _rebuild = true;
                        nextRepair = now + WatcherRetryInterval;
                    }

                    if (now >= nextFingerprint)
                    {
                        _verifyAll = true;
                        nextFingerprint = now + FingerprintInterval;
                    }
                    else if (now >= nextWorktree)
                    {
                        _verifyWorktrees = true;
                    }

                    if (now >= nextWorktree) nextWorktree = now + WorktreeInterval;
                    if (now >= nextDiscovery)
                    {
                        _discover = true;
                        nextDiscovery = now + DiscoveryInterval;
                    }

                    if (_repairWatcher || _verifyAll || _verifyWorktrees || _discover) SignalUnsafe();
                }
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
        }
    }

    private bool TryRestartWatcher(out Exception? error)
    {
        error = null;
        lock (_watcherSync)
        {
            if (Volatile.Read(ref _disposed) != 0) return false;
            _watcher?.Dispose();
            _watcher = null;
            Volatile.Write(ref _watcherHealthy, 0);
            try
            {
                var watcher = _watcherFactory(_root);
                watcher.Changed += OnChanged;
                watcher.Error += WatcherFailed;
                _watcher = watcher;
                Volatile.Write(ref _watcherHealthy, 1);
                watcher.Start();
                return WatcherHealthy;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException)
            {
                _watcher?.Dispose();
                _watcher = null;
                Volatile.Write(ref _watcherHealthy, 0);
                error = ex;
                return false;
            }
        }
    }

    private void SignalUnsafe()
    {
        if (_signaled) return;
        _signaled = true;
        _signal.Release();
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        _stop.Cancel();
        lock (_watcherSync)
        {
            _watcher?.Dispose();
            _watcher = null;
            Volatile.Write(ref _watcherHealthy, 0);
        }

        Task.WhenAll(_worker, _ticker).GetAwaiter().GetResult();
        _stop.Dispose();
        _signal.Dispose();
    }
}

internal sealed class FileSystemWorkspaceWatcher : ILocalWorkspaceWatcher
{
    private readonly FileSystemWatcher _watcher;

    public FileSystemWorkspaceWatcher(string root)
    {
        _watcher = new FileSystemWatcher(root)
        {
            IncludeSubdirectories = true,
            InternalBufferSize = 64 * 1024,
            NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.LastWrite
                | NotifyFilters.Size | NotifyFilters.CreationTime | NotifyFilters.Attributes
        };
        _watcher.Changed += ChangedEvent;
        _watcher.Created += ChangedEvent;
        _watcher.Deleted += ChangedEvent;
        _watcher.Renamed += RenamedEvent;
        _watcher.Error += ErrorEvent;
    }

    public event Action<string>? Changed;
    public event Action<Exception>? Error;

    public void Start() => _watcher.EnableRaisingEvents = true;

    private void ChangedEvent(object sender, FileSystemEventArgs args) => Changed?.Invoke(args.FullPath);

    private void RenamedEvent(object sender, RenamedEventArgs args)
    {
        Changed?.Invoke(args.OldFullPath);
        Changed?.Invoke(args.FullPath);
    }

    private void ErrorEvent(object sender, ErrorEventArgs args) => Error?.Invoke(args.GetException());

    public void Dispose() => _watcher.Dispose();
}
