using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using MbdGitTool.Core.Contracts;
using MbdGitTool.Core.Security;

namespace MbdGitTool.Host.Services;

/// <summary>
/// M2b-2 本地保留清理（启动 + <c>cleanupRetention</c> 命令；SRS FR-OP-06/09/11、D-017/H-05）：
/// <para>① <c>&lt;workspace&gt;\.trash\&lt;stamp&gt;</c> 超过 <see cref="TrashRetentionDays"/> 天（D-017 统一 30 天）；</para>
/// <para>② 各本地仓 <c>refs/backup/sync/*</c> 和 <c>refs/backup/restore/*</c> 超过
/// <see cref="AppConfig.EffectiveBackupRetentionDays"/>（只删本地 ref，不触碰远端）；</para>
/// <para>③ <c>operation_log</c> SQLite 行 + JSONL 行超过 <see cref="AppConfig.EffectiveAuditRetentionDays"/>
/// （默认 90 天，FR-OP-09/FR-OPS-02）。</para>
/// <para>清理及 journal 收口后写成功审计；收口失败时写结果未知审计并要求人工核对。
/// 绝不删除保留期内数据或未人工核对操作关联的备份、绝不写远端。</para>
/// </summary>
public sealed class RetentionService
{
    /// <summary><c>.trash</c> 保留天数（D-017 统一 30 天，固定策略）。</summary>
    public const int TrashRetentionDays = 30;

    /// <summary>清理审计动作名（operation_log.action 的本地管理扩展值）。</summary>
    public const string CleanupAction = "CLEANUP_RETENTION";

    private readonly AppConfig _config;
    private readonly OperationAuditService _audit;
    private readonly BackupRefService _backup;
    private readonly OperationJournal? _journal;
    private readonly OperationJournal _protectionJournal;

    public RetentionService(
        AppConfig config,
        OperationAuditService audit,
        BackupRefService? backup = null,
        OperationJournal? journal = null)
    {
        _config = config ?? throw new ArgumentNullException(nameof(config));
        _audit = audit ?? throw new ArgumentNullException(nameof(audit));
        _backup = backup ?? new BackupRefService(config);
        _journal = journal;
        _protectionJournal = journal ?? new OperationJournal(config);
    }

    /// <summary>执行一次保留清理（启动后台任务与 <c>cleanupRetention</c> 命令共用）。</summary>
    public async Task<RetentionCleanupDto> RunAsync(
        CleanupRetentionParams? parameters = null,
        bool writeAudit = true,
        CancellationToken cancellationToken = default)
    {
        _ = parameters;
        var stopwatch = Stopwatch.StartNew();
        var journalEntry = _journal is null
            ? null
            : await _journal.BeginAsync(CleanupAction, null, null, null, null, null, null, cancellationToken)
                .ConfigureAwait(false);
        if (_journal is not null && journalEntry is null)
            throw new IOException("无法写入操作日志，已停止保留清理");

        var mutationStarted = false;
        var closureAttempted = false;
        try
        {
            using var guard = await _protectionJournal.AcquireBackupGuardAsync(cancellationToken).ConfigureAwait(false);
            var protection = new BackupReviewService(_config, _protectionJournal)
                .ReadUnderGuard(journalEntry?.Id).Protection;
            cancellationToken.ThrowIfCancellationRequested();
            mutationStarted = true;
            var trashRemoved = CleanupTrash(protection);
            var deletePendingRemoved = new DeletePendingService(_config).CleanupExpired(TrashRetentionDays);
            var createBaselinesRemoved = await CleanupCreateBaselinesAsync(protection, cancellationToken).ConfigureAwait(false);
            var backupRefsRemoved = await _backup
                .CleanupExpiredAsync(_config.EffectiveBackupRetentionDays, protection, cancellationToken)
                .ConfigureAwait(false);

            var (auditRowsRemoved, auditJsonlRowsRemoved) = _audit.CleanupExpired();
            stopwatch.Stop();

            var result = new RetentionCleanupDto(
                TrashRemoved: trashRemoved,
                BackupRefsRemoved: backupRefsRemoved,
                AuditRowsRemoved: auditRowsRemoved,
                AuditJsonlRowsRemoved: auditJsonlRowsRemoved,
                WorkspaceAvailable: _config.HasWorkspace);

            cancellationToken.ThrowIfCancellationRequested();

            closureAttempted = true;
            if (_journal?.Complete(journalEntry, null) == false)
            {
                HostLog.Warn("保留清理日志收口失败，结果需人工核对");
                if (writeAudit)
                {
                    _audit.Record(
                        action: CleanupAction,
                        componentId: null,
                        repoType: null,
                        state: "N/A",
                        preHead: null,
                        postHead: null,
                        ok: false,
                        errorCode: BridgeErrorCodes.ReconcileUnknown,
                        durationMs: stopwatch.ElapsedMilliseconds,
                        actor: Environment.UserName,
                        requestId: Guid.NewGuid().ToString("N"),
                        result: JournalReconciler.UnknownApplied);
                }
                throw new CommandException(BridgeErrorCodes.ReconcileUnknown, OperationJournal.ClosureFailureMessage);
            }

            HostLog.Info(
                $"保留清理完成：trash={trashRemoved}/pending={deletePendingRemoved}/createBaselines={createBaselinesRemoved}（{TrashRetentionDays} 天）backupRefs={backupRefsRemoved}"
                + $"（{_config.EffectiveBackupRetentionDays} 天）auditDb={auditRowsRemoved}/jsonl={auditJsonlRowsRemoved}"
                + $"（{_config.EffectiveAuditRetentionDays} 天）ms={stopwatch.ElapsedMilliseconds}");

            if (writeAudit)
            {
                _audit.Record(
                    action: CleanupAction,
                    componentId: null,
                    repoType: null,
                    state: "N/A",
                    preHead: null,
                    postHead: null,
                    ok: true,
                    errorCode: null,
                    durationMs: stopwatch.ElapsedMilliseconds,
                    actor: Environment.UserName,
                    requestId: Guid.NewGuid().ToString("N"),
                    result: "OK");
            }

            return result;
        }
        catch when (!closureAttempted)
        {
            var closed = mutationStarted
                ? _journal?.MarkUnknown(journalEntry)
                : _journal?.Fail(journalEntry, BridgeErrorCodes.IoError);
            if (closed == false && mutationStarted)
                throw new CommandException(BridgeErrorCodes.ReconcileUnknown, OperationJournal.ClosureFailureMessage);
            throw;
        }
    }

    /// <summary>AC-OP-25：清理 30 天前的 refs/baseline/create/*（仅本地，不触远端）。</summary>
    private async Task<int> CleanupCreateBaselinesAsync(
        BackupProtectionSnapshot protection, CancellationToken cancellationToken)
    {
        if (!_config.HasWorkspace) return 0;
        var root = _config.WorkspaceRoot!;
        var cutoff = DateTime.UtcNow.AddDays(-TrashRetentionDays);
        var git = new GitCli(_config.WorkspaceRoot);
        var removed = 0;
        try
        {
            foreach (var repo in Directory.EnumerateDirectories(root))
            {
                if ((File.GetAttributes(repo) & FileAttributes.ReparsePoint) != 0) continue;
                var gitPath = Path.Combine(repo, ".git");
                if ((!Directory.Exists(gitPath) && !File.Exists(gitPath)) || protection.ProtectRefs(repo)) continue;
                var refs = await git.RunAsync(repo, new[] { "for-each-ref", "--format=%(refname)", "refs/baseline/create" }, cancellationToken).ConfigureAwait(false);
                if (!refs.Success) continue;
                foreach (var reference in refs.Stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                {
                    var parts = reference.Split('/');
                    if (parts.Length < 5 || !DateTime.TryParseExact(parts[3], "yyyyMMddHHmmss", CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var stamp)) continue;
                    if (stamp > cutoff) continue;
                    var delete = await git.RunAsync(repo, new[] { "update-ref", "-d", reference }, cancellationToken, TimeSpan.FromSeconds(20)).ConfigureAwait(false);
                    if (delete.Success) removed++;
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            HostLog.Warn($"CREATE 基线 ref 清理失败（{ex.GetType().Name}）");
        }
        return removed;
    }
    private int CleanupTrash(BackupProtectionSnapshot protection)
    {
        if (!_config.HasWorkspace)
        {
            return 0;
        }

        try
        {
            var paths = new PathPolicy(_config.WorkspaceRoot!);
            var batch = new BatchOperationService(
                _config,
                new RepoActionService(config: _config),
                new GitCli(_config.WorkspaceRoot),
                paths);
            return batch.CleanupTrash(TrashRetentionDays, protection);
        }
        catch (Exception ex) when (ex is ArgumentException
            or System.IO.IOException
            or UnauthorizedAccessException
            or InvalidOperationException)
        {
            HostLog.Warn($"清理 .trash 失败（{ex.GetType().Name}）");
            return 0;
        }
    }

    /// <summary>审计动作名（供测试/诊断断言）。</summary>
    public static string CleanupActionName => CleanupAction;
}
