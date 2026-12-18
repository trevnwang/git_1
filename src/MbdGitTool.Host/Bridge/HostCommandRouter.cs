using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using MbdGitTool.Core.Contracts;
using MbdGitTool.Core.Domain;
using MbdGitTool.Core.Files;
using MbdGitTool.Core.Security;
using MbdGitTool.Host.Services;
using Microsoft.Data.Sqlite;

namespace MbdGitTool.Host.Bridge;

/// <summary>
/// Host 命令路由（code-plan §4.10）：方法白名单 + params 反序列化/校验 + 每方法超时 + FS/git 并发闸 +
/// 缓存失效 + <c>E_*</c> 错误映射。与 WebView2 解耦，可单测。
/// </summary>
public sealed class HostCommandRouter : IDisposable
{
    /// <summary>请求体上限（spec 风险 1）。</summary>
    public const int MaxRequestBodyBytes = 64 * 1024;

    /// <summary>单响应序列化上限（超过返回 E_RESPONSE_TOO_LARGE）。</summary>
    public const int MaxResponseBytes = 2 * 1024 * 1024;

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    private static readonly HashSet<string> RecoveryGuardedMethods = new(StringComparer.Ordinal)
    {
        "bindComponent", "unbindComponent", "undoCreate", "runRepoAction", "runBatch", "retryFailed",
        "beginPullReview", "executePullReview",
        "restoreBackupRef", "cleanupRetention", "repairOperationLog",
        "markNotificationRead", "clearNotifications", "getBackupReviews", "confirmBackupReview"
    };

    private static readonly IReadOnlyDictionary<string, TimeSpan> Timeouts =
        new Dictionary<string, TimeSpan>(StringComparer.Ordinal)
        {
            ["getSnapshot"] = TimeSpan.FromSeconds(45),
            ["getSnapshotPage"] = TimeSpan.FromSeconds(120),
            ["completeSnapshotPages"] = TimeSpan.FromSeconds(5),
            ["getConfig"] = TimeSpan.FromSeconds(5),
            ["saveConfig"] = TimeSpan.FromSeconds(60),
            ["testGitea"] = TimeSpan.FromSeconds(45),
            ["restartApp"] = TimeSpan.FromSeconds(35),
            ["bindComponent"] = TimeSpan.FromSeconds(45),
            ["unbindComponent"] = TimeSpan.FromSeconds(10),
            ["getComponentManagement"] = TimeSpan.FromSeconds(5),
            ["getDeletePending"] = TimeSpan.FromSeconds(5),
            ["cancelDeletePending"] = TimeSpan.FromSeconds(10),
            ["undoCreate"] = TimeSpan.FromSeconds(60),
            ["refresh"] = TimeSpan.FromSeconds(120),
            ["getComponentDetail"] = TimeSpan.FromSeconds(45),
            ["getRepoDetail"] = TimeSpan.FromSeconds(10),
            ["getCommits"] = TimeSpan.FromSeconds(15),
            ["getRepoTree"] = TimeSpan.FromSeconds(10),
            ["getWorkspaceTree"] = TimeSpan.FromSeconds(10),
            ["openPath"] = TimeSpan.FromSeconds(8),
            ["runRepoAction"] = TimeSpan.FromSeconds(120),
            ["getRemoteRefs"] = TimeSpan.FromSeconds(20),
            ["getCiStatus"] = TimeSpan.FromSeconds(2),
            ["getHostInfo"] = TimeSpan.FromSeconds(2),

            // M2b 作业/批量：runBatch 仅受理入队（10s），查询/取消/重试均为内存操作（5s）。
            ["runBatch"] = TimeSpan.FromSeconds(10),
            ["beginPullReview"] = TimeSpan.FromSeconds(10),
            ["getPullReview"] = TimeSpan.FromSeconds(5),
            ["setPullReviewChoices"] = TimeSpan.FromSeconds(5),
            ["executePullReview"] = TimeSpan.FromSeconds(10),
            ["cancelPullReview"] = TimeSpan.FromSeconds(10),
            ["getJobs"] = TimeSpan.FromSeconds(5),
            ["getJobsItemPage"] = TimeSpan.FromSeconds(5),
            ["getJob"] = TimeSpan.FromSeconds(5),
            ["cancelJob"] = TimeSpan.FromSeconds(5),
            ["retryFailed"] = TimeSpan.FromSeconds(5),
            ["getNotifications"] = TimeSpan.FromSeconds(5),
            ["markNotificationRead"] = TimeSpan.FromSeconds(5),
            ["clearNotifications"] = TimeSpan.FromSeconds(5),
            ["getBackupReviews"] = TimeSpan.FromSeconds(10),
            ["confirmBackupReview"] = TimeSpan.FromSeconds(10),

            // M2b-2：审计查询/导出、备份 ref 列表/恢复、保留清理、审计重建（修复历史污染）。
            ["getOperationLog"] = TimeSpan.FromSeconds(10),
            ["exportOperationLog"] = TimeSpan.FromSeconds(30),
            ["repairOperationLog"] = TimeSpan.FromSeconds(120),
            ["getBackupRefs"] = TimeSpan.FromSeconds(20),
            ["restoreBackupRef"] = TimeSpan.FromSeconds(120),
            ["cleanupRetention"] = TimeSpan.FromSeconds(120)
        };

    private readonly SnapshotService _snapshots;
    private readonly PathPolicy? _paths;
    private readonly BridgeError? _workspaceError;
    private readonly FileTreeReader _reader = new();
    private readonly GitCli? _treeGit;
    private readonly IProcessLauncher? _treeLauncher;
    private readonly object _treeCacheSync = new();
    private TreeGeneration? _treeGeneration;
    private readonly CommitsService _commits;
    private readonly RepoActionService _actions;
    private readonly OperationJournal _journal;
    private readonly OperationAuditService _audit;
    private readonly NotificationStore? _notificationStore;
    private readonly NotificationService? _notifications;
    private readonly JobEngine _jobs;
    private readonly PullReviewService _pullReviews;
    private readonly BackupRefService _backup;
    private readonly RetentionService _retention;
    private readonly ComponentManagementService _management;
    private readonly JobStore _jobStore;
    private readonly BackupReviewService _backupReviews;
    private readonly DeletePendingService _deletePending;
    private readonly RemoteRefsService _remoteRefs;
    private readonly ComponentDetailService _componentDetail;
    private readonly RepoDetailService _repoDetail;
    private readonly CiStatusService _ci;
    private readonly HostInfoProvider _hostInfo;
    private readonly SemaphoreSlim _ioGate = new(4, 4);
    private readonly SemaphoreSlim _restartGate = new(1, 1);
    private readonly CancellationTokenSource _lifetime = new();
    private readonly CancellationTokenSource _startupLifetime = new();
    private readonly object _requestSync = new();
    private CancellationTokenSource _requestEpoch = new();
    private TaskCompletionSource _requestsIdle = CompletedRequestSource();
    private int _activeRequests;
    private bool _restartQuiescing;
    private bool _restartCommitted;
    private readonly ConfigEditService _configEditor;
    private readonly Func<CancellationToken, Task<bool>>? _restart;
    private volatile SnapshotIndex? _deliveredIndex;
    private Action<object>? _eventSink;
    private volatile bool _notificationWriteFailed;
    private readonly object _snapshotPageLock = new();
    private SnapshotPageSession? _snapshotPageSession;
    private readonly object _jobItemPageLock = new();
    private JobItemPageSession? _jobItemPageSession;
    private bool _disposed;

    public HostCommandRouter(
        AppConfig config,
        SnapshotService snapshots,
        IProcessLauncher? launcher = null,
        string? webView2Version = null,
        ConfigEditService? configEditor = null,
        Func<CancellationToken, Task<bool>>? restart = null)
        : this(config, snapshots, launcher, webView2Version, configEditor, restart, null)
    {
    }

    internal HostCommandRouter(
        AppConfig config,
        SnapshotService snapshots,
        IProcessLauncher? launcher,
        string? webView2Version,
        ConfigEditService? configEditor,
        Func<CancellationToken, Task<bool>>? restart,
        GitCli? treeGit)
    {
        ArgumentNullException.ThrowIfNull(config);
        _snapshots = snapshots ?? throw new ArgumentNullException(nameof(snapshots));
        _configEditor = configEditor ?? new ConfigEditService(
            _snapshots.Config,
            configPath: null,
            tokenProtector: null,
            environment: null,
            tokenReader: null,
            credentialStore: WindowsCredentialStore.Instance);
        _restart = restart;
        var workspaceGit = new GitCli(_snapshots.Config.WorkspaceRoot);
        _treeGit = treeGit ?? workspaceGit;
        _treeLauncher = launcher;
        _commits = new CommitsService(workspaceGit);

        // 单仓操作（M2）：网络类动作凭据由 token 注入（仅环境变量，不进入参数/日志/响应）；
        // P0-1 起 RepoActionService 还会在注入前校验 origin fetch/pushurl 与 Gitea base 的作用域。
        // M2b-2b：写前 journal（FR-SAFE-04）由同一实例注入，单仓五键 git 写前写 STARTED/DONE/FAILED。
        _journal = new OperationJournal(_snapshots.Config);
        _actions = new RepoActionService(git: workspaceGit, config: _snapshots.Config, journal: _journal);

        // G-P0-2 / AC-OP-33：审计-lite（每次 runRepoAction 成功/失败写 1 行 JSONL；不含 token/output）。
        // M2b-2：同一 OperationAuditService 双写 SQLite operation_log（初始化失败自动降级 JSONL-only）。
        _audit = new OperationAuditService(_snapshots.Config);
        _notificationStore = _audit.Database is { } notificationDatabase
            ? new NotificationStore(notificationDatabase)
            : null;
        _notifications = _notificationStore is null ? null : new NotificationService(_notificationStore);
        if (_notifications is not null) _notifications.Changed += OnNotificationsChanged;
        _snapshots.SnapshotPublished += OnSnapshotPublished;
        _snapshots.RemoteSyncCompleted += OnRemoteSyncCompleted;
        if (_snapshots.Current is { } currentSnapshot) OnSnapshotPublished(currentSnapshot);

        // M2b-2：备份 ref 列表/恢复（refs/backup/sync/*；恢复前写 refs/backup/restore/* 安全备份）。
        _backup = new BackupRefService(_snapshots.Config, git: workspaceGit, journal: _journal);

        // M2b-2：本地保留清理（.trash 30 天 / 备份 ref backup.retentionDays / 审计 auditRetentionDays）。
        _retention = new RetentionService(_snapshots.Config, _audit, _backup, journal: _journal);
        _management = new ComponentManagementService(_snapshots.Config);
        _jobStore = new JobStore(_snapshots.Config);
        _backupReviews = new BackupReviewService(_snapshots.Config, _journal);
        _deletePending = new DeletePendingService(_snapshots.Config);

        _remoteRefs = new RemoteRefsService(workspaceGit);

        // M2b 作业内核：后台单 worker 串行 job；事件经 EventSink（WebViewBridge 设置）推送 JOB_UPDATED。
        // 作业结束后失效派生缓存与“已交付快照”CAS 基线，避免批量写后紧接着的单仓写被误拒。
        _jobs = new JobEngine(
            _snapshots.Config,
            _snapshots,
            git: workspaceGit,
            actions: _actions,
            audit: _audit,
            onJobFinished: () =>
            {
                _deliveredIndex = null;
                InvalidateCaches();
            },
            journal: _journal,
            baseline: new BaselineSnapshotService(_snapshots.Config),
            tryRunIfManaged: _management.TryRunIfManaged);
        _jobs.EventSink = OnJobUpdated;
        _pullReviews = new PullReviewService(_snapshots, _actions, _jobs, _lifetime.Token);

        // M2b-2b 启动 reconcile（FR-SAFE-04 / ADR D-026）：异步后台扫描写前 journal 中 STARTED 未收口的
        // 条目，保守标记 UNKNOWN_APPLIED（HEAD 仅供核对，不能证明操作未执行），
        // 每条写 1 行 action=RECONCILE 审计并回写任务中心 item 文案。只读、绝不修改仓库；失败仅日志。
        StartupReconcile = Task.Run(() =>
        {
            try
            {
                var recoveredJobs = _jobs.GetJobs(new GetJobsParams(1));
                if (!recoveredJobs.Ok)
                    throw new IOException("无法加载和恢复作业历史");
                var reconciler = new JournalReconciler(
                    _journal,
                    _audit,
                    git: workspaceGit,
                    indexProvider: () => _snapshots.Index,
                    observer: result =>
                    {
                        _jobs.AnnotateReconcile(result.JobId, result.JobItemId, result.Status);
                        ObserveNotifications(service => service.ObserveRecovery(result));
                    });
                reconciler.Reconcile();
            }
            catch (Exception ex) when (ex is IOException
                or UnauthorizedAccessException
                or ArgumentException
                or InvalidOperationException
                or NotSupportedException)
            {
                HostLog.Warn($"启动 journal reconcile 失败（{ex.GetType().Name}）");
                throw;
            }
        });

        StartupRetention = Task.Run(async () =>
        {
            try
            {
                await StartupReconcile.WaitAsync(_startupLifetime.Token).ConfigureAwait(false);
                _startupLifetime.Token.ThrowIfCancellationRequested();
                await _retention.RunAsync(writeAudit: false, cancellationToken: _startupLifetime.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                HostLog.Info("启动保留清理已取消并跳过。");
            }
            catch (Exception ex)
            {
                HostLog.Warn($"启动恢复或保留清理失败，已跳过（{ex.GetType().Name}）");
            }
        });

        Func<SnapshotIndex> indexProvider = () => _snapshots.Index;
        _componentDetail = new ComponentDetailService(indexProvider, _actions);
        _repoDetail = new RepoDetailService(indexProvider, _commits);
        _ci = new CiStatusService(indexProvider);
        _hostInfo = new HostInfoProvider(webView2Version);

        if (!config.HasWorkspace)
        {
            _workspaceError = new BridgeError(
                BridgeErrorCodes.WorkspaceUnset,
                "未配置工作区根目录（config.json 的 workspaceRoot）");
            return;
        }

        try
        {
            _paths = new PathPolicy(config.WorkspaceRoot!);
        }
        catch (ArgumentException ex)
        {
            _workspaceError = new BridgeError(
                BridgeErrorCodes.WorkspaceInvalid,
                "工作区根目录非法：" + ex.Message,
                new Dictionary<string, object?> { ["root"] = config.WorkspaceRoot });
            return;
        }
    }

    private sealed record TreeGeneration(
        SnapshotIndex Index,
        RepoTreeService Repo,
        WorkspaceTreeService Workspace,
        OpenPathService OpenPath);

    /// <summary>是否配置并解析出合法工作区根（openPath/getRepoTree/getWorkspaceTree 前置）。</summary>
    public bool IsWorkspaceAvailable => _paths is not null;

    /// <summary>
    /// M2b-2 启动保留清理任务（构造时后台执行；诊断/测试可 await 其完成，
    /// 结果与 <c>cleanupRetention</c> 命令一致，失败只记日志不抛异常）。
    /// </summary>
    public Task StartupRetention { get; }

    /// <summary>
    /// M2b-2b 启动 journal reconcile 任务（构造时后台执行；诊断/测试可 await 其完成）。
    /// <para>扫描写前 journal 的未收口条目及旧判定 → 保守标记 UNKNOWN_APPLIED →
    /// 每条写 1 行 <c>action=RECONCILE</c> 审计 → 关联 job 时回写任务中心 item 文案；不修改仓库。
    /// journal 读取失败时任务失败，写操作会被拒绝。</para>
    /// </summary>
    public Task StartupReconcile { get; }

    /// <summary>
    /// Host 事件出口（由 <c>WebViewBridge</c> 在初始化后设置），包括作业、通知和本地过期事件。
    /// 由桥在 UI 线程序列化后 PostWebMessageAsJson。
    /// </summary>
    public Action<object>? EventSink
    {
        get => Volatile.Read(ref _eventSink);
        set => Volatile.Write(ref _eventSink, value);
    }

    /// <summary>路由分发（不抛异常：所有失败映射为 <see cref="CommandResult"/>）。</summary>
    public async Task<CommandResult> DispatchAsync(
        string? method,
        JsonElement? parameters,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(method))
        {
            return CommandResult.Failure(BridgeErrorCodes.InvalidRequest, "缺少 method");
        }

        var methodName = method.Trim();
        if (!Timeouts.TryGetValue(methodName, out var timeout))
        {
            return CommandResult.Failure(
                BridgeErrorCodes.UnknownMethod,
                $"未知方法：{methodName}",
                new Dictionary<string, object?> { ["method"] = methodName });
        }

        var tracked = methodName != "restartApp";
        CancellationTokenSource linked;
        var restartCancellation = CancellationToken.None;
        lock (_requestSync)
        {
            if (_disposed || _restartQuiescing || _restartCommitted)
                return CommandResult.Failure(BridgeErrorCodes.ActionNotAllowed,
                    "应用正在重启或等待此前未响应的操作结束，暂不能处理请求");
            if (tracked)
            {
                if (_activeRequests++ == 0)
                    _requestsIdle = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                restartCancellation = _requestEpoch.Token;
                linked = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token, restartCancellation, cancellationToken);
            }
            else
            {
                linked = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token, cancellationToken);
            }
        }
        using var linkedLifetime = linked;
        linked.CancelAfter(timeout);
        var stopwatch = Stopwatch.StartNew();
        var requestTracked = tracked;

        void ReleaseRequest()
        {
            lock (_requestSync)
            {
                if (!requestTracked) return;
                requestTracked = false;
                if (--_activeRequests == 0)
                    _requestsIdle.TrySetResult();
            }
        }

        try
        {
            if (RecoveryGuardedMethods.Contains(methodName))
            {
                try
                {
                    await StartupReconcile.WaitAsync(linked.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (!StartupReconcile.IsCompleted
                    && !_lifetime.IsCancellationRequested
                    && !restartCancellation.IsCancellationRequested
                    && !cancellationToken.IsCancellationRequested)
                {
                    return CommandResult.Failure(BridgeErrorCodes.ActionNotAllowed,
                        "启动恢复仍在核对上次未完成操作，请稍后重试");
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException
                    or ArgumentException or InvalidOperationException or NotSupportedException)
                {
                    return CommandResult.Failure(BridgeErrorCodes.Internal,
                        "启动恢复失败，无法安全执行写操作，请查看诊断日志");
                }
            }

            var result = methodName == "saveConfig"
                ? await SaveAndRestartAsync(parameters, linked.Token, ReleaseRequest).ConfigureAwait(false)
                : await DispatchCoreAsync(methodName, parameters, linked.Token).ConfigureAwait(false);
            stopwatch.Stop();
            HostLog.Info(
                $"api {methodName} ok={result.Ok} code={result.Error?.Code ?? "<none>"} ms={stopwatch.ElapsedMilliseconds}");
            return result;
        }
        catch (CommandException ex)
        {
            stopwatch.Stop();
            HostLog.Warn($"api {methodName} 失败 code={ex.Error.Code} ms={stopwatch.ElapsedMilliseconds}");
            return CommandResult.Failure(ex.Error);
        }
        catch (OperationCanceledException)
        {
            stopwatch.Stop();
            var message = _lifetime.IsCancellationRequested || cancellationToken.IsCancellationRequested || restartCancellation.IsCancellationRequested
                ? "请求已取消"
                : $"请求超时：{methodName}";
            if (RecoveryGuardedMethods.Contains(methodName) || methodName is
                "saveConfig" or "cancelDeletePending" or "cancelJob" or "exportOperationLog")
                message += "；结果可能未知，请先人工核对";
            HostLog.Warn($"api {methodName} 取消/超时 ms={stopwatch.ElapsedMilliseconds}");
            return CommandResult.Failure(
                BridgeErrorCodes.Timeout,
                message,
                new Dictionary<string, object?> { ["method"] = methodName });
        }
        catch (JsonException)
        {
            return CommandResult.Failure(BridgeErrorCodes.InvalidArgument, "params 不是合法 JSON");
        }
        catch (UnauthorizedAccessException)
        {
            return CommandResult.Failure(BridgeErrorCodes.AccessDenied, "没有权限访问请求的资源");
        }
        catch (IOException)
        {
            return CommandResult.Failure(BridgeErrorCodes.IoError, "请求的资源读取失败（IO）");
        }
        catch (Exception ex)
        {
            // 不把异常消息/绝对路径透给 UI；只记类型。
            HostLog.Error($"api {methodName} 内部错误：{ex.GetType().Name}");
            return CommandResult.Failure(
                BridgeErrorCodes.Internal,
                $"内部错误（{ex.GetType().Name}）",
                new Dictionary<string, object?> { ["method"] = methodName });
        }
        finally
        {
            if (tracked) ReleaseRequest();
        }
    }

    private async Task<CommandResult> SaveAndRestartAsync(
        JsonElement? parameters,
        CancellationToken cancellationToken,
        Action releaseRequest)
    {
        var input = ParseParams<SaveConfigParams>(parameters);
        await _restartGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            lock (_requestSync)
            {
                if (_disposed || _restartQuiescing || _restartCommitted)
                    return CommandResult.Failure(BridgeErrorCodes.ActionNotAllowed,
                        "应用正在重启或等待此前未响应的操作结束，暂不能保存配置");
            }
            cancellationToken.ThrowIfCancellationRequested();
            var result = await Task.Run(() => _configEditor.Save(input)).ConfigureAwait(false);
            if (!result.Ok || result.Data is not ConfigSaveResult saved || !saved.RestartRequired)
                return result;

            releaseRequest();
            using var restartLifetime = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
            restartLifetime.CancelAfter(Timeouts["restartApp"]);
            bool restarted;
            try
            {
                restarted = _restart is not null
                    && await _restart(restartLifetime.Token).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                HostLog.Warn($"配置保存后的重启失败（{ex.GetType().Name}）");
                restarted = false;
            }

            if (!restarted)
                return CommandResult.Failure(BridgeErrorCodes.Internal,
                    "配置已保存，但自动重启失败；当前进程仍使用旧配置。"
                    + "若操作未响应，部分功能及重试可能暂不可用；请检查后再试，必要时退出后重新启动",
                    new Dictionary<string, object?> { ["saved"] = true, ["restartRequired"] = true });

            lock (_requestSync)
            {
                _restartCommitted = true;
                _restartQuiescing = true;
            }
            return CommandResult.Success(saved with { Restarting = true });
        }
        finally
        {
            _restartGate.Release();
        }
    }

    private async Task<CommandResult> RestartAppAsync(CancellationToken cancellationToken)
    {
        await _restartGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            lock (_requestSync)
            {
                if (_disposed || _restartQuiescing || _restartCommitted)
                    return CommandResult.Failure(BridgeErrorCodes.ActionNotAllowed,
                        "应用正在重启或等待此前未响应的操作结束，暂不能重启");
            }
            if (_restart is null || !await _restart(cancellationToken).ConfigureAwait(false))
                return CommandResult.Failure(BridgeErrorCodes.Internal,
                    "无法安全完成重启；当前进程仍使用旧配置，任务可能已中断或无法持久化。"
                    + "若操作未响应，部分功能及重试可能暂不可用；请检查后再试，必要时退出后重新启动");
            lock (_requestSync)
            {
                _restartCommitted = true;
                _restartQuiescing = true;
            }
            return CommandResult.Success(new { restarting = true });
        }
        finally
        {
            _restartGate.Release();
        }
    }

    /// <summary>refresh 后清空树/详情/git 注解/提交缓存。</summary>
    public void InvalidateCaches()
    {
        // Retiring the generation keeps older in-flight reads from repopulating the current cache.
        lock (_treeCacheSync) _treeGeneration = null;
        _commits.InvalidateAll();
    }

    public async Task<bool> PrepareForRestartAsync(CancellationToken cancellationToken)
    {
        await Task.Yield();
        CancellationTokenSource requestEpoch;
        Task requestsIdle;
        lock (_requestSync)
        {
            if (_disposed || _restartQuiescing || _restartCommitted) return false;
            _restartQuiescing = true;
            requestEpoch = _requestEpoch;
            requestsIdle = _requestsIdle.Task;
        }
        requestEpoch.Cancel();
        _startupLifetime.Cancel();
        try
        {
            await Task.WhenAll(requestsIdle, StartupRetention, StartupReconcile)
                .WaitAsync(cancellationToken).ConfigureAwait(false);
            await _pullReviews.StopAsync(cancellationToken).ConfigureAwait(false);
            if (!await _jobs.PrepareForRestartAsync(cancellationToken).ConfigureAwait(false))
                return false;
            return await GitProcessRegistry.StopAndWaitForExitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return false;
        }
    }

    public void ResumeAfterRestartFailure()
    {
        CancellationTokenSource epoch;
        Task settled;
        lock (_requestSync)
        {
            if (_disposed || !_restartQuiescing || _restartCommitted) return;
            epoch = _requestEpoch;
            settled = Task.WhenAll(_requestsIdle.Task, StartupRetention, StartupReconcile);
        }
        if (settled.IsCompleted)
            ResumeSettledEpoch(epoch);
        else
            _ = ResumeWhenSettledAsync(epoch, settled);
    }

    private async Task ResumeWhenSettledAsync(CancellationTokenSource epoch, Task settled)
    {
        try { await settled.ConfigureAwait(false); }
        catch (Exception ex) when (ex is not OutOfMemoryException) { }
        ResumeSettledEpoch(epoch);
    }

    private void ResumeSettledEpoch(CancellationTokenSource epoch)
    {
        lock (_requestSync)
        {
            if (_disposed || !_restartQuiescing || _restartCommitted || !ReferenceEquals(_requestEpoch, epoch))
                return;
        }
        _jobs.ResumeAfterRestartFailure();
        lock (_requestSync)
        {
            if (_disposed || !_restartQuiescing || _restartCommitted || !ReferenceEquals(_requestEpoch, epoch))
                return;
            _requestEpoch = new CancellationTokenSource();
            _restartQuiescing = false;
        }
        epoch.Dispose();
    }

    private static TaskCompletionSource CompletedRequestSource()
    {
        var source = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        source.SetResult();
        return source;
    }

    public void Dispose()
    {
        CancellationTokenSource requestEpoch;
        lock (_requestSync)
        {
            if (_disposed) return;
            _disposed = true;
            requestEpoch = _requestEpoch;
        }
        _lifetime.Cancel();
        requestEpoch.Cancel();
        _startupLifetime.Cancel();
        _snapshots.SnapshotPublished -= OnSnapshotPublished;
        _snapshots.RemoteSyncCompleted -= OnRemoteSyncCompleted;
        if (_notifications is not null) _notifications.Changed -= OnNotificationsChanged;
        _pullReviews.Dispose();
        _jobs.Dispose();
        _ioGate.Dispose();
    }

    private CommandResult AccessNotifications(Func<NotificationStore, CommandResult> action)
    {
        try
        {
            if (_notificationStore is not null) return action(_notificationStore);
        }
        catch (Exception ex) when (ex is SqliteException or IOException or InvalidDataException
            or UnauthorizedAccessException or InvalidOperationException)
        {
            HostLog.Warn($"通知数据库操作失败（{ex.GetType().Name}）");
        }
        return CommandResult.Failure(BridgeErrorCodes.Internal, "通知数据库不可用，请检查日志后重试");
    }

    private async Task<CommandResult?> PrepareNotificationsAsync(CancellationToken cancellationToken)
    {
        var jobs = _jobs.GetJobs(new GetJobsParams(1));
        if (!jobs.Ok) return jobs;
        var delivered = await _jobs.WaitForRecoveryNotificationsAsync(cancellationToken).ConfigureAwait(false);
        if (_notificationWriteFailed)
            return CommandResult.Failure(BridgeErrorCodes.Internal, "部分通知保存失败，请检查日志并重启应用");
        if (!delivered)
            return CommandResult.Failure(BridgeErrorCodes.Internal, "任务通知尚未保存，请检查通知数据库后重试");
        return null;
    }

    private bool ObserveNotifications(Action<NotificationService> observer, bool retryable = false)
    {
        if (_notifications is null) return false;
        try
        {
            observer(_notifications);
            return true;
        }
        catch (Exception ex) when (ex is SqliteException or IOException or InvalidDataException
            or UnauthorizedAccessException or InvalidOperationException)
        {
            if (!retryable) _notificationWriteFailed = true;
            HostLog.Warn($"通知保存失败（{ex.GetType().Name}）");
            OnNotificationsChanged();
            return false;
        }
    }

    private void OnSnapshotPublished(SnapshotDto snapshot)
    {
        if (snapshot.Freshness?.LocalStale == true)
            ForwardEvent(new { @event = "LOCAL_FRESHNESS_STALE", generatedAt = snapshot.GeneratedAt });
        ObserveNotifications(service => service.ObserveSnapshot(snapshot));
    }

    private void OnRemoteSyncCompleted(RemoteSyncOutcome outcome) =>
        ObserveNotifications(service =>
        {
            if (outcome.Status == RemoteSyncStatus.Success) service.ObserveRemoteSuccess();
            else service.ObserveRemoteFailure(outcome.Status == RemoteSyncStatus.AuthenticationFailure);
        });

    private void OnJobUpdated(object payload)
    {
        var notificationSaved = true;
        if (payload is JobUpdatedEventDto job
            && job.State is "SUCCESS" or "PARTIAL" or "FAILED" or "CANCELED" or "INTERRUPTED" or "PREVIEW")
            notificationSaved = ObserveNotifications(service => service.ObserveJob(job.Current), retryable: true);
        ForwardEvent(payload);
        if (!notificationSaved) throw new InvalidOperationException("任务通知未能持久化");
    }

    private void OnNotificationsChanged() => ForwardEvent(new { @event = "NOTIFICATIONS_UPDATED" });

    private void ForwardEvent(object payload)
    {
        try { EventSink?.Invoke(payload); }
        catch (InvalidOperationException ex) { HostLog.Warn($"事件推送失败（{ex.GetType().Name}）"); }
    }

    private async Task<CommandResult> DispatchCoreAsync(
        string method,
        JsonElement? parameters,
        CancellationToken cancellationToken)
    {
        switch (method)
        {
            case "getSnapshotPage":
                {
                    var args = ParseParams<SnapshotPageParams>(parameters);
                    if (args.Offset < 0 || args.Limit is < 1 or > 100 || (args.Refresh && args.SnapshotId is not null))
                        return CommandResult.Failure(BridgeErrorCodes.InvalidArgument, "快照分页参数无效");
                    if (args.SnapshotId is null)
                    {
                        if (args.Offset != 0)
                            return CommandResult.Failure(BridgeErrorCodes.InvalidArgument, "首次读取快照必须从第 0 项开始");
                        var original = args.Refresh
                            ? await _snapshots.RefreshAsync(cancellationToken).ConfigureAwait(false)
                            : await _snapshots.GetSnapshotAsync(cancellationToken).ConfigureAwait(false);
                        if (args.Refresh) InvalidateCaches();
                        var filtered = ApplyManagementFilter(original);
                        lock (_snapshotPageLock)
                        {
                            if (!ReferenceEquals(_snapshots.Current, original))
                                return CommandResult.Failure(BridgeErrorCodes.ConcurrentChange, "快照已发生变化，请重新加载");
                            _snapshotPageSession = new SnapshotPageSession(Guid.NewGuid().ToString("N"), original, filtered);
                            return GetSnapshotPage(_snapshotPageSession, args.Offset, args.Limit);
                        }
                    }
                    lock (_snapshotPageLock)
                    {
                        var session = _snapshotPageSession;
                        if (session is null || session.Id != args.SnapshotId || !ReferenceEquals(_snapshots.Current, session.Original))
                            return CommandResult.Failure(BridgeErrorCodes.ConcurrentChange, "分页快照已失效，请重新加载");
                        return GetSnapshotPage(session, args.Offset, args.Limit);
                    }
                }
            case "completeSnapshotPages":
                {
                    var args = ParseParams<SnapshotPageParams>(parameters);
                    lock (_snapshotPageLock)
                    {
                        var session = _snapshotPageSession;
                        if (session is null || session.Id != args.SnapshotId || !session.Complete ||
                            !ReferenceEquals(_snapshots.Current, session.Original))
                            return CommandResult.Failure(BridgeErrorCodes.ConcurrentChange, "分页快照未完整读取或已失效，请重新加载");
                        _deliveredIndex = SnapshotIndex.Build(session.Original);
                        _snapshotPageSession = null;
                        return CommandResult.Success(new { completed = true });
                    }
                }
            case "getSnapshot":
                {
                    var snapshot = ApplyManagementFilter(await _snapshots.GetSnapshotAsync(cancellationToken).ConfigureAwait(false));
                    // 记录“用户实际看到的快照”，写操作 CAS 以它为基线（AC-SAFE-15）。
                    _deliveredIndex = _snapshots.Index;
                    return CommandResult.Success(snapshot);
                }

            case "refresh":
                {
                    var snapshot = ApplyManagementFilter(await _snapshots.RefreshAsync(cancellationToken).ConfigureAwait(false));
                    _deliveredIndex = _snapshots.Index;
                    InvalidateCaches();
                    return CommandResult.Success(snapshot);
                }

            case "bindComponent":
                {
                    var parsedBind = ParseParams<BindComponentParams>(parameters);
                    var ids = parsedBind.ComponentId?.Trim();
                    var display = parsedBind.DisplayName;
                    var (ok, error, missing, displayName) = await _management.BindAsync(ids, display, cancellationToken).ConfigureAwait(false);
                    if (!ok) return CommandResult.Failure(error!);
                    _audit.Record("COMPONENT_BIND", ids, null, null, null, null, true, null, 0,
                        actor: Environment.UserName, requestId: Guid.NewGuid().ToString("N"), result: "OK");
                    InvalidateCaches();
                    return CommandResult.Success(new
                    {
                        componentId = ids,
                        displayName = displayName ?? ids,
                        isManaged = true,
                        isDeleted = false,
                        missingRepos = missing
                    });
                }

            case "unbindComponent":
                {
                    var parsedUnbind = ParseParams<UnbindComponentParams>(parameters);
                    var componentId = parsedUnbind.ComponentId?.Trim();
                    var mode = parsedUnbind.Mode?.Trim().ToUpperInvariant();
                    if (mode == "LOCAL_DELETE")
                    {
                        if (string.IsNullOrWhiteSpace(componentId))
                            return CommandResult.Failure(BridgeErrorCodes.InvalidArgument, "缺少 componentId");
                        if (!string.Equals(parsedUnbind.ConfirmText?.Trim(), componentId, StringComparison.Ordinal))
                            return CommandResult.Failure(BridgeErrorCodes.ConfirmRequired, "LOCAL_DELETE 需输入组件 ID 强确认");
                        var batchParams = new RunBatchParams(
                            Kind: "DELETE",
                            ComponentIds: new[] { componentId },
                            RepoTypes: new[] { "DESIGN", "IMPL", "MIL", "SIL" },
                            Args: new Dictionary<string, System.Text.Json.JsonElement>
                            {
                                ["confirm"] = System.Text.Json.JsonSerializer.SerializeToElement(true),
                                ["confirmText"] = System.Text.Json.JsonSerializer.SerializeToElement(componentId),
                            });
                        var accepted = _jobs.RunBatch(batchParams);
                        if (!accepted.Ok) return accepted;
                        var acceptedData = accepted.Data;
                        var jobId = acceptedData?.GetType().GetProperty("JobId")?.GetValue(acceptedData)?.ToString();
                        if (string.IsNullOrWhiteSpace(jobId))
                            return CommandResult.Failure(BridgeErrorCodes.Internal, "DELETE 作业未返回 jobId");
                        JobDto? job = null;
                        for (var i = 0; i < 240; i++)
                        {
                            var polled = _jobs.GetJob(new GetJobParams(jobId));
                            if (!polled.Ok) return polled;
                            job = polled.Data as JobDto;
                            if (job is not null && job.State is "SUCCESS" or "PARTIAL" or "FAILED" or "CANCELED" or "INTERRUPTED") break;
                            await Task.Delay(500, cancellationToken).ConfigureAwait(false);
                        }
                        if (job is null) return CommandResult.Failure(BridgeErrorCodes.Timeout, "DELETE 作业等待超时");
                        var allDeleted = job.Items.All(item => item.State is "OK" or "SKIPPED");
                        if (!allDeleted || job.State != "SUCCESS")
                        {
                            _audit.Record("COMPONENT_UNBIND", componentId, null, null, null, null, false,
                                BridgeErrorCodes.DeletePartial, 0, actor: Environment.UserName,
                                requestId: Guid.NewGuid().ToString("N"), jobId: jobId, result: "PARTIAL");
                            return CommandResult.Failure(new BridgeError(
                                BridgeErrorCodes.DeletePartial,
                                $"本地删除部分失败（{job.Items.Count(item => item.State is "OK" or "SKIPPED")}/{job.Items.Count} 成功）；组件保持纳管，未标记已移出",
                                new Dictionary<string, object?> { ["jobId"] = jobId, ["state"] = job.State, ["items"] = job.Items }));
                        }
                        var (markOk, markError) = _management.MarkDeleted(componentId);
                        if (!markOk) return CommandResult.Failure(markError!);
                        InvalidateCaches();
                        _audit.Record("COMPONENT_UNBIND", componentId, null, null, null, null, true,
                            null, 0, actor: Environment.UserName, requestId: Guid.NewGuid().ToString("N"), jobId: jobId, result: "OK");
                        return CommandResult.Success(new { componentId, mode = "LOCAL_DELETE", jobId, state = job.State, isManaged = false, isDeleted = true, items = job.Items });
                    }
                    if (mode is not (null or "STOP_MANAGE"))
                        return CommandResult.Failure(BridgeErrorCodes.InvalidArgument, "mode 必须是 STOP_MANAGE 或 LOCAL_DELETE");
                    var (ok, error) = _management.StopManage(componentId);
                    if (!ok) return CommandResult.Failure(error!);
                    InvalidateCaches();
                    _audit.Record("COMPONENT_UNBIND", componentId, null, null, null, null, true, null, 0,
                        actor: Environment.UserName, requestId: Guid.NewGuid().ToString("N"), result: "STOP_MANAGE");
                    return CommandResult.Success(new { componentId, mode = "STOP_MANAGE", isManaged = false, isDeleted = false });
                }

            case "undoCreate":
                {
                    var parsedUndo = ParseParams<UndoCreateParams>(parameters);
                    var managementError = EnsureJobTargetsManaged(
                        parsedUndo.JobId,
                        item => item.State == "OK" && !string.IsNullOrWhiteSpace(item.BaselineRef));
                    if (managementError is not null) return managementError;
                    return _jobs.RunCreateUndo(parsedUndo.JobId);
                }
            case "getComponentManagement":
                return CommandResult.Success(new { items = _management.List() });
            case "getDeletePending":
                return CommandResult.Success(new { items = _deletePending.List() });

            case "cancelDeletePending":
                {
                    var cancelParams = ParseParams<GetComponentDetailParams>(parameters);
                    var cancelId = cancelParams.ComponentId?.Trim();
                    if (string.IsNullOrWhiteSpace(cancelId))
                        return CommandResult.Failure(BridgeErrorCodes.InvalidArgument, "缺少 componentId");
                    var removed = _deletePending.Cancel(cancelId, null);
                    return CommandResult.Success(new { componentId = cancelId, removed });
                }
            case "getConfig":
                {
                    var cfg = _snapshots.Config;
                    return CommandResult.Success(new
                    {
                        workspaceRoot = cfg.WorkspaceRoot,
                        giteaBaseUrl = cfg.GiteaBaseUrl,
                        giteaOrg = cfg.GiteaOrg,
                        allowInsecureHttp = cfg.AllowInsecureHttp,
                        hasToken = !string.IsNullOrWhiteSpace(cfg.GiteaToken),
                        configPath = AppConfig.DefaultConfigPath,
                        loadError = cfg.LoadError,
                    });
                }

            case "testGitea":
                {
                    var p = ParseParams<TestGiteaParams>(parameters);
                    var baseUrl = p.GiteaBaseUrl?.Trim() ?? _snapshots.Config.GiteaBaseUrl;
                    var org = p.GiteaOrg?.Trim() ?? _snapshots.Config.GiteaOrg;
                    var token = string.IsNullOrWhiteSpace(p.Token) ? _snapshots.Config.GiteaToken : p.Token.Trim();
                    var allowInsecureHttp = _configEditor.EffectiveAllowInsecureHttp(p.AllowInsecureHttp);
                    if (string.IsNullOrWhiteSpace(baseUrl) || string.IsNullOrWhiteSpace(org))
                        return CommandResult.Failure(BridgeErrorCodes.GiteaConfigInvalid, "请先填写 Gitea 地址与组织");
                    if (Uri.TryCreate(baseUrl, UriKind.Absolute, out var testUri)
                        && testUri.Scheme == Uri.UriSchemeHttp
                        && !allowInsecureHttp
                        && !string.IsNullOrWhiteSpace(token))
                        return CommandResult.Failure(BridgeErrorCodes.GiteaInsecureHttp,
                            "HTTP Gitea 必须显式允许不安全 HTTP 才能发送凭据");
                    try
                    {
                        var client = new GiteaClient(baseUrl, org, token, allowInsecureHttp: allowInsecureHttp);
                        var repos = await client.GetOrgReposAsync(cancellationToken).ConfigureAwait(false);
                        return CommandResult.Success(new { reachable = true, repoCount = repos.Count, baseUrl, org });
                    }
                    catch (GiteaApiException ex)
                    {
                        var code = ex.StatusCode is 401 or 403 ? BridgeErrorCodes.AuthFailed : BridgeErrorCodes.RemoteNotFound;
                        if (code == BridgeErrorCodes.AuthFailed)
                            ObserveNotifications(service => service.ObserveRemoteFailure(authenticationFailure: true));
                        return CommandResult.Failure(new BridgeError(code, $"Gitea 连接失败（HTTP {ex.StatusCode}）：{ex.Message}"));
                    }
                    catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
                    {
                        return CommandResult.Failure(new BridgeError(BridgeErrorCodes.Network, $"Gitea 不可达：{ex.GetType().Name}"));
                    }
                }

            case "restartApp":
                return await RestartAppAsync(cancellationToken).ConfigureAwait(false);
            case "getHostInfo":
                return CommandResult.Success(_hostInfo.Get());

            case "getComponentDetail":
                {
                    await EnsureSnapshotAsync(cancellationToken).ConfigureAwait(false);
                    var parsed = ParseParams<GetComponentDetailParams>(parameters);
                    return _componentDetail.Get(parsed);
                }

            case "getCiStatus":
                {
                    await EnsureSnapshotAsync(cancellationToken).ConfigureAwait(false);
                    return _ci.Get(ParseParams<GetCiStatusParams>(parameters));
                }

            case "runRepoAction":
                {
                    var parsed = ParseParams<RunRepoActionParams>(parameters);
                    var managementError = EnsureManagedComponents(new[] { parsed.ComponentId });
                    if (managementError is not null) return managementError;
                    var requestId = Guid.NewGuid().ToString("N");
                    var actor = Environment.UserName;

                    // AC-SAFE-15：先保留“用户请求所依据快照”的 HEAD 作为 CAS 基线，再做写前 read-through。
                    var requestIndex = _deliveredIndex ?? _snapshots.Index;
                    var hasRequestHead = TryGetRepoHead(
                        requestIndex,
                        parsed.ComponentId,
                        parsed.RepoType,
                        out var requestHead,
                        out _);

                    await _snapshots.RefreshAsync(cancellationToken).ConfigureAwait(false);

                    if (hasRequestHead)
                    {
                        var hasRefreshedHead = TryGetRepoHead(
                            _snapshots.Index,
                            parsed.ComponentId,
                            parsed.RepoType,
                            out var refreshedHead,
                            out var refreshedState);

                        // 外部工具在用户点击后改变 HEAD（或仓消失）：零写、审计 1 行、E_CONCURRENT_CHANGE。
                        if (!hasRefreshedHead
                            || !string.Equals(requestHead, refreshedHead, StringComparison.OrdinalIgnoreCase))
                        {
                            _audit.Record(
                                parsed.Action,
                                parsed.ComponentId,
                                parsed.RepoType,
                                refreshedState ?? "UNKNOWN",
                                requestHead,
                                refreshedHead,
                                ok: false,
                                errorCode: BridgeErrorCodes.ConcurrentChange,
                                durationMs: 0,
                                actor: actor,
                                requestId: requestId);

                            return CommandResult.Failure(
                                BridgeErrorCodes.ConcurrentChange,
                                "仓库状态在用户操作后发生变化（HEAD 已改变）；请刷新后重试",
                                new Dictionary<string, object?>
                                {
                                    ["action"] = parsed.Action,
                                    ["componentId"] = parsed.ComponentId,
                                    ["repoType"] = parsed.RepoType,
                                    ["snapshotHead"] = requestHead,
                                    ["currentHead"] = refreshedHead,
                                    ["requestId"] = requestId
                                });
                        }
                    }

                    // M2：真实单仓操作（异步执行，不走 _ioGate，避免长任务占满 FS/git 并发闸）。
                    // G-P0-2 / AC-OP-33：动作返回前写审计-lite（成功/失败/异常都写 1 行，不含 token/output）。
                    var result = await _actions
                        .RunAsync(
                            parsed,
                            _snapshots.Index,
                            cancellationToken,
                            execution =>
                            {
                                execution.Actor = actor;
                                execution.RequestId = requestId;
                                _audit.Record(execution);
                            })
                        .ConfigureAwait(false);

                    // M2 P1-2：写操作成功后失效快照缓存/派生缓存，下一次请求按现有 refresh 机制重建（CAS 才能拿到新 HEAD）。
                    if (result.Ok)
                    {
                        InvalidateCaches();
                        // 成功后重建快照并把它作为下一次动作的“已交付基线”，避免紧接着的下一动作被 CAS 误拒。
                        await _snapshots.RefreshAsync(cancellationToken).ConfigureAwait(false);
                        _deliveredIndex = _snapshots.Index;
                    }

                    return result;
                }

            case "runBatch":
                {
                    // 仅受理入队（不等待执行；执行在 JobEngine 后台 worker，事件走 JOB_UPDATED）。
                    var parsed = ParseParams<RunBatchParams>(parameters);
                    var managementError = EnsureManagedComponents(parsed.ComponentIds);
                    if (managementError is not null) return managementError;
                    return _jobs.RunBatch(parsed);
                }

            case "beginPullReview":
                {
                    var parsed = ParseParams<BeginPullReviewParams>(parameters);
                    var managementError = EnsureManagedComponents(parsed.ComponentIds);
                    if (managementError is not null) return managementError;
                    return _pullReviews.Begin(parsed);
                }
            case "getPullReview":
                return _pullReviews.Get(ParseParams<GetPullReviewParams>(parameters));
            case "setPullReviewChoices":
                return _pullReviews.SetChoices(ParseParams<SetPullReviewChoicesParams>(parameters));
            case "executePullReview":
                {
                    var parsed = ParseParams<PullReviewIdParams>(parameters);
                    var targets = _pullReviews.GetTargetComponentIds(parsed.ReviewId);
                    var managementError = EnsureManagedComponents(targets);
                    if (managementError is not null) return managementError;
                    return _pullReviews.Execute(parsed);
                }
            case "cancelPullReview":
                return await _pullReviews.CancelAsync(ParseParams<PullReviewIdParams>(parameters), cancellationToken)
                    .ConfigureAwait(false);

            case "getJobs":
                {
                    var parsed = ParseParams<GetJobsParams>(parameters);
                    return _jobs.GetJobs(parsed);
                }

            case "getJobsItemPage":
                {
                    var args = ParseParams<JobItemPageParams>(parameters);
                    if (args.Offset < 0 || args.ItemOffset < 0 || args.ItemLimit is < 1 or > 100
                        || args.SnapshotId is { Length: 0 })
                        return CommandResult.Failure(BridgeErrorCodes.InvalidArgument, "任务逐仓分页参数无效");
                    var segment = args.Segment?.Trim().ToLowerInvariant();
                    if (args.SnapshotId is null)
                    {
                        if (args.ItemOffset != 0)
                            return CommandResult.Failure(BridgeErrorCodes.InvalidArgument, "任务逐仓分页必须从第 0 项开始");
                        var result = _jobs.GetJobs(new GetJobsParams(1, args.Offset, segment));
                        if (!result.Ok) return result;
                        if (result.Data is not JobsDto { Jobs.Count: 1 } jobs)
                            return CommandResult.Failure(BridgeErrorCodes.ConcurrentChange, "任务列表已发生变化，请重新加载");
                        lock (_jobItemPageLock)
                        {
                            _jobItemPageSession = new JobItemPageSession(Guid.NewGuid().ToString("N"), jobs, args.Offset, segment);
                            return GetJobItemPage(_jobItemPageSession, args.ItemOffset, args.ItemLimit);
                        }
                    }
                    lock (_jobItemPageLock)
                    {
                        var session = _jobItemPageSession;
                        if (session is null || session.Id != args.SnapshotId)
                            return CommandResult.Failure(BridgeErrorCodes.ConcurrentChange, "任务逐仓分页已失效，请重新加载");
                        if (session.Offset != args.Offset || session.Segment != segment)
                            return CommandResult.Failure(BridgeErrorCodes.InvalidArgument, "任务逐仓分页参数发生变化");
                        return GetJobItemPage(session, args.ItemOffset, args.ItemLimit);
                    }
                }

            case "getJob":
                {
                    var parsed = ParseParams<GetJobParams>(parameters);
                    return _jobs.GetJob(parsed);
                }

            case "cancelJob":
                {
                    var parsed = ParseParams<CancelJobParams>(parameters);
                    return _jobs.CancelJob(parsed);
                }

            case "retryFailed":
                {
                    var parsed = ParseParams<RetryFailedParams>(parameters);
                    var managementError = EnsureJobTargetsManaged(
                        parsed.JobId,
                        item => item.State is "FAILED" or "INTERRUPTED" or "CANCELED");
                    if (managementError is not null) return managementError;
                    return _jobs.RetryFailed(parsed);
                }

            case "getOperationLog":
                {
                    // FR-OP-09：operation_log 查询（SQLite；无 token；降级时返回 E_INTERNAL）。
                    var parsed = ParseParams<GetOperationLogParams>(parameters);
                    return _audit.GetOperationLog(parsed);
                }

            case "exportOperationLog":
                {
                    // FR-OP-09：导出 CSV/JSON 到 %LOCALAPPDATA%\MbdGitTool\exports\（返回路径给 UI）。
                    var parsed = ParseParams<ExportOperationLogParams>(parameters);
                    return await RunIoAsync(
                            () => _audit.ExportOperationLog(parsed),
                            cancellationToken)
                        .ConfigureAwait(false);
                }

            case "repairOperationLog":
                {
                    // M2b-2b / ADR D-026 P1-4：删除并重建 operation_log 后从 JSONL/回退队列回填
                    // （清理历史测试污染）；必须 args.confirm=true；自身审计 1 行且不写回退。
                    var parsed = ParseParams<RepairOperationLogParams>(parameters);
                    return await RunIoAsync(
                            () => _audit.RepairOperationLog(parsed),
                            cancellationToken)
                        .ConfigureAwait(false);
                }

            case "getBackupRefs":
                {
                    // FR-OP-11：列出本地 refs/backup/sync/*（componentId + 可选 repoType；缺省 = 四仓全部）。
                    await EnsureSnapshotAsync(cancellationToken).ConfigureAwait(false);
                    var parsed = ParseParams<GetBackupRefsParams>(parameters);
                    return await RunIoAsync(
                            () => GetBackupRefsAsync(parsed, cancellationToken),
                            cancellationToken)
                        .ConfigureAwait(false);
                }

            case "restoreBackupRef":
                {
                    // FR-OP-11/AC-OP-30：预检 → 当前 HEAD 备份到 refs/backup/restore/<ts>/<TYPE> → reset --hard <ref>。
                    var parsed = ParseParams<RestoreBackupRefParams>(parameters);
                    var managementError = EnsureManagedComponents(new[] { parsed.ComponentId });
                    if (managementError is not null) return managementError;
                    if (parsed.Confirm != true)
                    {
                        return CommandResult.Failure(
                            BridgeErrorCodes.ConfirmRequired,
                            "restoreBackupRef 会改写本地 HEAD，需 args.confirm=true 二次确认",
                            new Dictionary<string, object?>
                            {
                                ["action"] = "RESTORE_BACKUP",
                                ["requiresConfirm"] = true
                            });
                    }

                    var requestId = Guid.NewGuid().ToString("N");
                    var actor = Environment.UserName;
                    await _snapshots.RefreshAsync(cancellationToken).ConfigureAwait(false);

                    var resolveError = TryGetLocalRepoPath(
                        _snapshots.Index,
                        parsed.ComponentId,
                        parsed.RepoType,
                        out var localPath,
                        out var repoRef);
                    if (resolveError is not null)
                    {
                        return resolveError;
                    }

                    var repoType = repoRef.Repo.RepoType;

                    var stopwatch = Stopwatch.StartNew();
                    var (restored, restoreError) = await _backup
                        .RestoreAsync(localPath, repoType, parsed.Ref, cancellationToken)
                        .ConfigureAwait(false);
                    stopwatch.Stop();

                    if (restoreError is not null || restored is null)
                    {
                        _audit.Record(
                            action: "RESTORE_BACKUP",
                            componentId: parsed.ComponentId,
                            repoType: repoType,
                            state: repoRef.Repo.State,
                            preHead: null,
                            postHead: null,
                            ok: false,
                            errorCode: restoreError?.Code ?? BridgeErrorCodes.GitFailed,
                            durationMs: stopwatch.ElapsedMilliseconds,
                            actor: actor,
                            requestId: requestId,
                            backupRef: parsed.Ref);
                        return CommandResult.Failure(restoreError ?? new BridgeError(
                            BridgeErrorCodes.GitFailed,
                            "restoreBackupRef 失败（可重试）"));
                    }

                    _audit.Record(
                        action: "RESTORE_BACKUP",
                        componentId: parsed.ComponentId,
                        repoType: repoType,
                        state: repoRef.Repo.State,
                        preHead: restored.PreHead,
                        postHead: restored.PostHead,
                        ok: true,
                        errorCode: null,
                        durationMs: stopwatch.ElapsedMilliseconds,
                        actor: actor,
                        requestId: requestId,
                        backupRef: restored.Ref);

                    InvalidateCaches();
                    await _snapshots.RefreshAsync(cancellationToken).ConfigureAwait(false);
                    _deliveredIndex = _snapshots.Index;
                    HostLog.Info($"api restoreBackupRef ok ref={restored.Ref} ms={stopwatch.ElapsedMilliseconds}");
                    return CommandResult.Success(restored);
                }

            case "cleanupRetention":
                {
                    // M2b-2：本地保留清理（.trash 30 天 / 备份 ref 30 天 / 审计 90 天；只删本地，不触远端）。
                    var parsed = ParseParams<CleanupRetentionParams>(parameters);
                    var summary = await _retention.RunAsync(parsed, writeAudit: true, cancellationToken).ConfigureAwait(false);
                    return CommandResult.Success(summary);
                }

            case "getBackupReviews":
                {
                    var parsed = ParseParams<BackupReviewPageParams>(parameters);
                    if (parsed.Limit is < 1 or > 200 || parsed.Offset < 0)
                        return CommandResult.Failure(BridgeErrorCodes.InvalidArgument,
                            "备份核对分页参数无效：limit 必须为 1–200，offset 不能为负数");
                    var items = await _backupReviews.GetReviewsAsync(cancellationToken).ConfigureAwait(false);
                    return GetBackupReviewPage(items, parsed.Offset, parsed.Limit);
                }

            case "confirmBackupReview":
                {
                    var parsed = ParseParams<ConfirmBackupReviewParams>(parameters);
                    if (parsed.Confirm != true)
                        return CommandResult.Failure(BridgeErrorCodes.ConfirmRequired,
                            "请先人工核对操作及相关备份，并明确确认");
                    if (string.IsNullOrWhiteSpace(parsed.Id))
                        return CommandResult.Failure(BridgeErrorCodes.InvalidArgument, "缺少待核对操作 id");
                    await _backupReviews.ConfirmAsync(parsed.Id, cancellationToken).ConfigureAwait(false);
                    return CommandResult.Success(new { reviewed = true });
                }

            case "getNotifications":
                {
                    var parsed = ParseParams<GetNotificationsParams>(parameters);
                    if (parsed.Limit is < 1 or > 200 || parsed.Offset < 0)
                        return CommandResult.Failure(BridgeErrorCodes.InvalidArgument,
                            "通知分页参数无效：limit 必须为 1–200，offset 不能为负数");
                    var unavailable = await PrepareNotificationsAsync(cancellationToken).ConfigureAwait(false);
                    if (unavailable is not null) return unavailable;
                    return AccessNotifications(store =>
                        CommandResult.Success(store.GetPage(parsed.Limit, parsed.Offset)));
                }

            case "markNotificationRead":
                {
                    var parsed = ParseParams<MarkNotificationReadParams>(parameters);
                    if (parsed.Id is <= 0)
                        return CommandResult.Failure(BridgeErrorCodes.InvalidArgument, "通知 id 必须为正数");
                    var unavailable = await PrepareNotificationsAsync(cancellationToken).ConfigureAwait(false);
                    if (unavailable is not null) return unavailable;
                    return AccessNotifications(store =>
                    {
                        if (parsed.Id is not { } id)
                            return CommandResult.Success(new { updated = store.MarkAllRead() });
                        return store.MarkRead(id)
                            ? CommandResult.Success(new { updated = 1 })
                            : CommandResult.Failure(BridgeErrorCodes.NotFound, "通知不存在");
                    });
                }

            case "clearNotifications":
                {
                    var unavailable = await PrepareNotificationsAsync(cancellationToken).ConfigureAwait(false);
                    if (unavailable is not null) return unavailable;
                    return AccessNotifications(store => CommandResult.Success(new { cleared = store.Clear() }));
                }

            case "getRemoteRefs":
                {
                    await EnsureSnapshotAsync(cancellationToken).ConfigureAwait(false);
                    var parsed = ParseParams<GetRemoteRefsParams>(parameters);
                    var resolveError = TryGetLocalRepoPath(
                        _snapshots.Index,
                        parsed.ComponentId,
                        parsed.RepoType,
                        out var localPath,
                        out _);
                    if (resolveError is not null)
                    {
                        return resolveError;
                    }

                    return await RunIoAsync(
                            () => _remoteRefs.GetAsync(localPath, cancellationToken),
                            cancellationToken)
                        .ConfigureAwait(false);
                }

            case "getRepoDetail":
                {
                    await EnsureSnapshotAsync(cancellationToken).ConfigureAwait(false);
                    var parsed = ParseParams<GetRepoDetailParams>(parameters);
                    return await RunIoAsync(
                            () => _repoDetail.GetAsync(parsed, cancellationToken),
                            cancellationToken)
                        .ConfigureAwait(false);
                }

            case "getCommits":
                {
                    await EnsureSnapshotAsync(cancellationToken).ConfigureAwait(false);
                    var parsed = ParseParams<GetCommitsParams>(parameters);
                    var resolveError = TryGetLocalRepoPath(
                        _snapshots.Index,
                        parsed.ComponentId,
                        parsed.RepoType,
                        out var localPath,
                        out _);
                    if (resolveError is not null)
                    {
                        return resolveError;
                    }

                    var skip = parsed.Skip ?? 0;
                    var take = parsed.Take ?? 100;
                    return await RunIoAsync(
                            () => _commits.GetAsync(localPath, skip, take, cancellationToken),
                            cancellationToken)
                        .ConfigureAwait(false);
                }

            case "getRepoTree":
                {
                    var workspaceFailure = RequireWorkspace();
                    if (workspaceFailure is not null)
                    {
                        return workspaceFailure;
                    }

                    await EnsureSnapshotAsync(cancellationToken).ConfigureAwait(false);
                    var parsed = ParseParams<GetRepoTreeParams>(parameters);
                    return await RunIoAsync(
                            () => ReadTreeAsync(
                                generation => generation.Repo.GetTreeAsync(parsed, cancellationToken),
                                cancellationToken),
                            cancellationToken)
                        .ConfigureAwait(false);
                }

            case "getWorkspaceTree":
                {
                    var workspaceFailure = RequireWorkspace();
                    if (workspaceFailure is not null)
                    {
                        return workspaceFailure;
                    }

                    await EnsureSnapshotAsync(cancellationToken).ConfigureAwait(false);
                    var parsed = ParseParams<GetWorkspaceTreeParams>(parameters);
                    return await RunIoAsync(
                            () => ReadTreeAsync(
                                generation => generation.Workspace.GetTreeAsync(parsed, cancellationToken),
                                cancellationToken),
                            cancellationToken)
                        .ConfigureAwait(false);
                }

            case "openPath":
                {
                    var workspaceFailure = RequireWorkspace();
                    if (workspaceFailure is not null)
                    {
                        return workspaceFailure;
                    }

                    await EnsureSnapshotAsync(cancellationToken).ConfigureAwait(false);
                    var parsed = ParseParams<OpenPathParams>(parameters);
                    return await RunIoAsync(
                            () => GetTreeGeneration().OpenPath.OpenAsync(parsed, cancellationToken),
                            cancellationToken)
                        .ConfigureAwait(false);
                }

            default:
                return CommandResult.Failure(
                    BridgeErrorCodes.UnknownMethod,
                    $"未知方法：{method}",
                    new Dictionary<string, object?> { ["method"] = method });
        }
    }

    private TreeGeneration GetTreeGeneration()
    {
        lock (_treeCacheSync)
        {
            var sourceIndex = _snapshots.Index;
            if (_treeGeneration is null || !ReferenceEquals(_treeGeneration.Index, sourceIndex))
            {
                var filteredSnapshot = sourceIndex.Snapshot is null
                    ? null
                    : ApplyManagementFilter(sourceIndex.Snapshot);
                var treeIndex = SnapshotIndex.Build(filteredSnapshot);
                var annotations = new GitStatusIndex(_treeGit);
                Func<SnapshotIndex> indexProvider = () => treeIndex;
                _treeGeneration = new TreeGeneration(
                    sourceIndex,
                    new RepoTreeService(indexProvider, _paths!, _reader, annotations),
                    new WorkspaceTreeService(indexProvider, _paths!, _reader, annotations),
                    new OpenPathService(_paths!, indexProvider, annotations, _treeLauncher));
            }

            return _treeGeneration;
        }
    }

    private async Task<CommandResult> ReadTreeAsync(
        Func<TreeGeneration, Task<CommandResult>> read,
        CancellationToken cancellationToken)
    {
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var generation = GetTreeGeneration();
            var result = await read(generation).ConfigureAwait(false);
            lock (_treeCacheSync)
            {
                if (ReferenceEquals(_treeGeneration, generation)
                    && ReferenceEquals(_snapshots.Index, generation.Index))
                    return result;
            }
        }
    }

    private async Task EnsureSnapshotAsync(CancellationToken cancellationToken)
    {
        if (_snapshots.Current is null)
        {
            await _snapshots.GetSnapshotAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    private CommandResult? RequireWorkspace()
    {
        if (_paths is null)
        {
            return CommandResult.Failure(_workspaceError ?? new BridgeError(
                BridgeErrorCodes.WorkspaceUnset,
                "工作区未配置"));
        }

        if (!Directory.Exists(_paths.Root))
        {
            return CommandResult.Failure(
                BridgeErrorCodes.WorkspaceInvalid,
                "工作区根目录不存在或不可读",
                new Dictionary<string, object?> { ["root"] = _paths.Root });
        }

        return null;
    }

    private static bool TryGetRepoHead(
        SnapshotIndex index,
        string? componentId,
        string? repoType,
        out string? head,
        out string? state)
    {
        head = null;
        state = null;
        if (!index.TryGetRepo(componentId, repoType, out var repo))
        {
            return false;
        }

        head = string.IsNullOrWhiteSpace(repo.Repo.HeadSha) ? null : repo.Repo.HeadSha;
        state = repo.Repo.State;
        return true;
    }

    private static CommandResult? TryGetLocalRepoPath(
        SnapshotIndex index,
        string? componentId,
        string? repoType,
        out string localPath,
        out RepoRef repo)
    {
        localPath = string.Empty;
        var resolveError = RepoResolver.TryResolve(index, componentId, repoType, out repo);
        if (resolveError is not null)
        {
            return CommandResult.Failure(resolveError);
        }

        if (!repo.Repo.IsLocal || string.IsNullOrWhiteSpace(repo.Repo.LocalPath))
        {
            return CommandResult.Failure(
                BridgeErrorCodes.RepoNotLocal,
                $"仓库未克隆：{RepoResolver.RepoName(repo)}",
                new Dictionary<string, object?> { ["repoType"] = repo.Repo.RepoType });
        }

        localPath = repo.Repo.LocalPath;
        return null;
    }

    /// <summary>
    /// <c>getBackupRefs</c> 实现：componentId 必填；repoType 缺省 = 该组件全部已克隆仓，
    /// 逐仓 <c>git for-each-ref refs/backup/sync</c> 后合并（单仓 git 失败不吞掉错误：全失败才返回错误）。
    /// </summary>
    private async Task<CommandResult> GetBackupRefsAsync(
        GetBackupRefsParams parsed,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(parsed.ComponentId))
        {
            return CommandResult.Failure(
                BridgeErrorCodes.InvalidArgument,
                "缺少必填参数 componentId",
                new Dictionary<string, object?> { ["field"] = "componentId" });
        }

        var index = _snapshots.Index;
        if (!index.TryGetComponent(parsed.ComponentId, out var component))
        {
            return CommandResult.Failure(
                BridgeErrorCodes.NotFound,
                "未找到组件：" + parsed.ComponentId.Trim(),
                new Dictionary<string, object?> { ["componentId"] = parsed.ComponentId });
        }

        var targets = new List<RepoRef>();
        if (!string.IsNullOrWhiteSpace(parsed.RepoType))
        {
            var resolveError = TryGetLocalRepoPath(
                index,
                parsed.ComponentId,
                parsed.RepoType,
                out _,
                out var single);
            if (resolveError is not null)
            {
                return resolveError;
            }

            targets.Add(single);
        }
        else
        {
            foreach (var repo in component.Repos)
            {
                if (!repo.IsLocal || string.IsNullOrWhiteSpace(repo.LocalPath))
                {
                    continue;
                }

                targets.Add(new RepoRef(component.ComponentId, component, repo));
            }

            if (targets.Count == 0)
            {
                return CommandResult.Failure(
                    BridgeErrorCodes.RepoNotLocal,
                    "组件没有已克隆的本地仓，无法列出备份 ref",
                    new Dictionary<string, object?> { ["componentId"] = parsed.ComponentId });
            }
        }

        var refs = new List<BackupRefDto>();
        BridgeError? firstError = null;
        foreach (var target in targets)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var result = await _backup
                .GetBackupRefsAsync(target.Repo.LocalPath, target.Repo.RepoType, cancellationToken)
                .ConfigureAwait(false);
            if (result.Ok && result.Data is BackupRefsDto page)
            {
                refs.AddRange(page.Refs);
            }
            else
            {
                firstError ??= result.Error;
            }
        }

        if (refs.Count == 0 && firstError is not null)
        {
            return CommandResult.Failure(firstError);
        }

        refs.Sort((left, right) => string.CompareOrdinal(right.Ref, left.Ref));
        return CommandResult.Success(new BackupRefsDto(refs));
    }

    private static T ParseParams<T>(JsonElement? parameters)
        where T : class
    {
        try
        {
            if (parameters is null
                || parameters.Value.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null)
            {
                return JsonSerializer.Deserialize<T>("{}", JsonOptions)
                    ?? throw new CommandException(BridgeErrorCodes.InvalidArgument, "params 不能为空");
            }

            if (parameters.Value.ValueKind != JsonValueKind.Object)
            {
                throw new CommandException(BridgeErrorCodes.InvalidArgument, "params 必须是 JSON 对象");
            }

            return JsonSerializer.Deserialize<T>(parameters.Value.GetRawText(), JsonOptions)
                ?? throw new CommandException(BridgeErrorCodes.InvalidArgument, "params 不能为 null");
        }
        catch (JsonException ex)
        {
            throw new CommandException(
                BridgeErrorCodes.InvalidArgument,
                "params 类型非法：" + ex.Message,
                new Dictionary<string, object?> { ["field"] = ex.Path });
        }
        catch (NotSupportedException)
        {
            throw new CommandException(BridgeErrorCodes.InvalidArgument, "params 包含不支持的 JSON 结构");
        }
    }

    private async Task<CommandResult> RunIoAsync(
        Func<Task<CommandResult>> work,
        CancellationToken cancellationToken)
    {
        await _ioGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return await Task.Run(work, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _ioGate.Release();
        }
    }

    private async Task<CommandResult> RunIoAsync(
        Func<CommandResult> work,
        CancellationToken cancellationToken)
    {
        await _ioGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return await Task.Run(work, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _ioGate.Release();
        }
    }
    /// <summary>AC-OP-31/32：默认视图过滤 is_managed=0/is_deleted=1；无管理记录视为纳管。</summary>
    private SnapshotDto ApplyManagementFilter(SnapshotDto snapshot)
    {
        var hidden = _management.HiddenComponentIds().ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (hidden.Count == 0) return snapshot;
        var components = snapshot.Components.Where(component => !hidden.Contains(component.ComponentId)).ToList();
        var repos = components.Sum(component => component.Repos.Count);
        var missing = components.Sum(component => component.Repos.Count(repo => !repo.IsLocal));
        return snapshot with
        {
            Components = components,
            Counts = new CountsDto(components.Count, repos, missing)
        };
    }

    private CommandResult? EnsureManagedComponents(IEnumerable<string?>? componentIds)
    {
        if (componentIds is null) return null;

        foreach (var componentId in componentIds
            .Where(value => !string.IsNullOrWhiteSpace(value))
            .Select(value => value!.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (!_management.IsManaged(componentId))
            {
                return CommandResult.Failure(
                    BridgeErrorCodes.ActionNotAllowed,
                    $"组件 {componentId} 已停止管理，不能执行仓库写操作");
            }
        }

        return null;
    }

    private CommandResult? EnsureJobTargetsManaged(string? jobId, Func<JobItemDto, bool> isTarget)
    {
        if (string.IsNullOrWhiteSpace(jobId)) return null;

        var result = _jobs.GetJob(new GetJobParams(jobId));
        if (!result.Ok) return result;
        if (result.Data is not JobDto job)
            return CommandResult.Failure(BridgeErrorCodes.Internal, "无法读取作业目标组件");

        return EnsureManagedComponents(job.Items.Where(isTarget).Select(item => item.ComponentId));
    }

    private sealed record BackupReviewPageParams(int Limit = 50, int Offset = 0);
    private sealed record ConfirmBackupReviewParams(string? Id = null, bool? Confirm = null);
    private sealed record BackupReviewPageDto(IReadOnlyList<BackupReviewDto> Items, int Total, int? NextOffset);

    private static CommandResult GetBackupReviewPage(IReadOnlyList<BackupReviewDto> items, int offset, int limit)
    {
        var count = Math.Min(limit, Math.Max(0, items.Count - offset));
        while (true)
        {
            var end = offset + count;
            var page = new BackupReviewPageDto(items.Skip(offset).Take(count).ToArray(),
                items.Count, end < items.Count ? end : null);
            // Reserve room for the bridge envelope and even a maximally escaped request ID.
            if (JsonSerializer.Serialize(page, JsonOptions).Length <= MaxResponseBytes - 6 * MaxRequestBodyBytes - 1024)
                return CommandResult.Success(page);
            if (count <= 1)
                return CommandResult.Failure(BridgeErrorCodes.ResponseTooLarge, "单条备份核对记录过大，无法分页传输");
            count /= 2;
        }
    }

    private sealed record SnapshotPageParams(string? SnapshotId = null, int Offset = 0, int Limit = 100, bool Refresh = false);
    private sealed record SnapshotPageDto(string SnapshotId, int Total, int Offset, int? NextOffset, SnapshotDto Snapshot);

    private sealed class SnapshotPageSession(string id, SnapshotDto original, SnapshotDto snapshot)
    {
        public string Id { get; } = id;
        public SnapshotDto Original { get; } = original;
        public SnapshotDto Snapshot { get; } = snapshot;
        public int NextOffset { get; set; }
        public bool Complete { get; set; }
    }

    private static CommandResult GetSnapshotPage(SnapshotPageSession session, int offset, int limit)
    {
        if (session.Complete || offset != session.NextOffset)
            return CommandResult.Failure(BridgeErrorCodes.InvalidArgument, "快照页顺序无效，请重新加载");
        var total = session.Snapshot.Components.Count;
        var count = Math.Min(limit, total - offset);
        while (true)
        {
            var next = offset + count;
            var page = new SnapshotPageDto(session.Id, total, offset, next < total ? next : null,
                session.Snapshot with { Components = session.Snapshot.Components.Skip(offset).Take(count).ToArray() });
            // 留出桥接封装与请求 ID 的空间；桥接限制按序列化字符串长度判断。
            if (JsonSerializer.Serialize(page, JsonOptions).Length <= MaxResponseBytes / 2)
            {
                session.NextOffset = next;
                session.Complete = next == total;
                return CommandResult.Success(page);
            }
            if (count <= 1)
                return CommandResult.Failure(BridgeErrorCodes.ResponseTooLarge, "单个组件或快照元数据过大，无法分页传输");
            count /= 2;
        }
    }

    private sealed record JobItemPageParams(
        string? SnapshotId = null, int Offset = 0, string? Segment = null, int ItemOffset = 0, int ItemLimit = 100);
    private sealed record JobItemPageDto(
        string SnapshotId, int Total, int? NextOffset, int ActiveTotal, int HistoryTotal,
        JobDto Job, int ItemOffset, int? NextItemOffset);

    private sealed class JobItemPageSession(string id, JobsDto page, int offset, string? segment)
    {
        public string Id { get; } = id;
        public JobsDto Page { get; } = page;
        public int Offset { get; } = offset;
        public string? Segment { get; } = segment;
        public int NextItemOffset { get; set; }
        public bool Complete { get; set; }
    }

    private CommandResult GetJobItemPage(JobItemPageSession session, int offset, int limit)
    {
        if (session.Complete || offset != session.NextItemOffset)
            return CommandResult.Failure(BridgeErrorCodes.InvalidArgument, "任务逐仓分页顺序无效，请重新加载");
        var job = session.Page.Jobs[0];
        var total = job.Items.Count;
        var count = Math.Min(limit, total - offset);
        while (true)
        {
            var next = offset + count;
            var page = new JobItemPageDto(
                session.Id, session.Page.Total, session.Page.NextOffset, session.Page.ActiveTotal, session.Page.HistoryTotal,
                job with { Items = job.Items.Skip(offset).Take(count).ToArray() }, offset, next < total ? next : null);
            if (JsonSerializer.Serialize(page, JsonOptions).Length <= MaxResponseBytes / 2)
            {
                session.NextItemOffset = next;
                session.Complete = next == total;
                if (session.Complete) _jobItemPageSession = null;
                return CommandResult.Success(page);
            }
            if (count <= 1)
            {
                _jobItemPageSession = null;
                return CommandResult.Failure(BridgeErrorCodes.ResponseTooLarge, "单个逐仓结果或任务信息过大，无法分页传输");
            }
            count /= 2;
        }
    }
}
