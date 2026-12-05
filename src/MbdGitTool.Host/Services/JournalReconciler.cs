using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using MbdGitTool.Core.Contracts;
using MbdGitTool.Core.Domain;

namespace MbdGitTool.Host.Services;

/// <summary>
/// 单条 journal 条目的 reconcile 结果（供 HostCommandRouter 映射到任务中心/诊断）。
/// <para>当前 journal 缺少证明操作未执行的证据，未收口条目均为
/// <see cref="JournalReconciler.UnknownApplied"/>，需要人工核对。</para>
/// </summary>
public sealed record JournalReconcileResult(
    string EntryId,
    string Action,
    string? ComponentId,
    string? RepoType,
    string? JobId,
    string? JobItemId,
    string Status,
    string? PreHead,
    string? CurrentHead);

/// <summary>reconcile 汇总：逐条结果 + 两个分支计数（诊断/测试断言用）。</summary>
public sealed record JournalReconcileReport(IReadOnlyList<JournalReconcileResult> Items)
{
    /// <summary>本次处理的未收口及历史更正条目总数。</summary>
    public int Total => Items.Count;

    /// <summary>有证据证明未应用的条目数（保留兼容字段）。</summary>
    public int NotApplied => Count(JournalReconciler.NotApplied);

    /// <summary>无法证明未应用的条目数。</summary>
    public int UnknownApplied => Count(JournalReconciler.UnknownApplied);

    private int Count(string status)
    {
        var count = 0;
        foreach (var item in Items)
        {
            if (string.Equals(item.Status, status, StringComparison.Ordinal))
            {
                count++;
            }
        }

        return count;
    }
}

/// <summary>
/// 启动 reconcile（FR-SAFE-04 / NFR-REL-03 / ADR D-026 M2b-2b）：
/// <list type="number">
/// <item>扫描 journal 中未收口的 STARTED，以及旧版仅凭 HEAD 判为 NOT_APPLIED 的条目；</item>
/// <item>读取该仓当前 HEAD 作为核对信息；HEAD 一致不能证明其他引用、工作区或远端未变化，
/// 故未收口条目判定为 <see cref="UnknownApplied"/>（不猜成功，提示核对）；</item>
/// <item>追加 RECONCILED 后持久化 <c>action=RECONCILE</c> 审计并在 journal 确认；
/// 中途崩溃时按 journal ID 补写或去重，保留 jobId/jobItemId 关联；</item>
/// <item><b>绝不修改仓库</b>（只读 <c>git rev-parse HEAD</c>）。</item>
/// </list>
/// </summary>
public sealed class JournalReconciler
{
    /// <summary>reconcile 审计动作名（operation_log.action 扩展值）。</summary>
    public const string ReconcileAction = "RECONCILE";

    /// <summary>有证据证明写操作未应用（保留兼容值）。</summary>
    public const string NotApplied = "NOT_APPLIED";

    /// <summary>无法证明未应用（不猜测成功，需人工核对）。</summary>
    public const string UnknownApplied = "UNKNOWN_APPLIED";

    private readonly OperationJournal _journal;
    private readonly OperationAuditService _audit;
    private readonly GitCli _git;
    private readonly Func<SnapshotIndex>? _indexProvider;
    private readonly Action<JournalReconcileResult>? _observer;

    /// <param name="journal">写前 journal（读取 STARTED 条目并追加 RECONCILED）。</param>
    /// <param name="audit">审计（每条 reconcile 写 1 行 action=RECONCILE；不写回退队列）。</param>
    /// <param name="git">git 封装（只读 rev-parse；可空 = 默认） 。</param>
    /// <param name="indexProvider">当前快照索引（journal 条目缺 localPath 时按 componentId+repoType 解析路径）。</param>
    /// <param name="observer">reconcile 结果观察者（HostCommandRouter 用于回写任务中心 item 文案）。</param>
    public JournalReconciler(
        OperationJournal journal,
        OperationAuditService audit,
        GitCli? git = null,
        Func<SnapshotIndex>? indexProvider = null,
        Action<JournalReconcileResult>? observer = null)
    {
        _journal = journal ?? throw new ArgumentNullException(nameof(journal));
        _audit = audit ?? throw new ArgumentNullException(nameof(audit));
        _git = git ?? new GitCli();
        _indexProvider = indexProvider;
        _observer = observer;
    }

    /// <summary>执行一次 reconcile；无法读取或保存恢复结果时抛出异常以阻止后续写操作。</summary>
    public JournalReconcileReport Reconcile()
    {
        IReadOnlyList<JournalEntry> entries;
        try
        {
            entries = _journal.ReadAll();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            HostLog.Warn($"启动 reconcile 读取 journal 失败（{ex.GetType().Name}）");
            throw;
        }

        var latest = new Dictionary<string, JournalEntry>(StringComparer.Ordinal);
        foreach (var entry in entries)
        {
            latest[entry.Id] = entry;
        }

        var candidates = new List<JournalEntry>();
        HashSet<string>? recordedAuditIds = null;
        foreach (var entry in latest.Values)
        {
            if (entry.Status == OperationJournal.StatusStarted
                || (entry.Status == OperationJournal.StatusReconciled
                    && entry.ReconcileStatus == NotApplied))
            {
                candidates.Add(entry);
            }
            else if (entry.Status == OperationJournal.StatusReconciled
                && entry.ReconcileStatus == UnknownApplied)
            {
                EnsureAuditRecorded(entry, ref recordedAuditIds);
                Observe(new JournalReconcileResult(
                    entry.Id, entry.Action, entry.ComponentId, entry.RepoType, entry.JobId,
                    entry.JobItemId, UnknownApplied, entry.PreHead, entry.CurrentHead));
            }
        }

        if (candidates.Count == 0)
        {
            return new JournalReconcileReport(Array.Empty<JournalReconcileResult>());
        }

        var results = new List<JournalReconcileResult>(candidates.Count);
        foreach (var entry in candidates)
        {
            JournalReconcileResult result;
            try
            {
                result = ReconcileEntry(entry, ref recordedAuditIds);
            }
            catch (Exception ex) when (ex is IOException
                or UnauthorizedAccessException
                or ArgumentException
                or InvalidOperationException
                or NotSupportedException)
            {
                HostLog.Warn($"启动 reconcile 单条失败（{ex.GetType().Name}）：{entry.Id}");
                throw;
            }

            results.Add(result);
            Observe(result);
        }

        if (results.Count > 0)
        {
            HostLog.Warn(
                $"启动 reconcile 完成：{results.Count} 条 journal（NOT_APPLIED="
                + results.FindAll(item => item.Status == NotApplied).Count
                + "，UNKNOWN_APPLIED="
                + results.FindAll(item => item.Status == UnknownApplied).Count
                + "）；不猜测成功，未修改任何仓库");
        }

        return new JournalReconcileReport(results);
    }

    private void Observe(JournalReconcileResult result) => _observer?.Invoke(result);

    private JournalReconcileResult ReconcileEntry(JournalEntry entry, ref HashSet<string>? recordedAuditIds)
    {
        var localPath = ResolveLocalPath(entry);
        var currentHead = localPath is null ? null : ReadCurrentHead(localPath);

        // HEAD 不能证明远端、其他引用或工作区没有变化。
        const string status = UnknownApplied;
        const string errorCode = BridgeErrorCodes.ReconcileUnknown;

        if (!_journal.Reconcile(entry, status, currentHead, errorCode))
            throw new IOException("无法保存写前 journal 的恢复结果");

        EnsureAuditRecorded(entry with
        {
            Status = OperationJournal.StatusReconciled,
            ReconcileStatus = status,
            CurrentHead = currentHead,
            ErrorCode = errorCode,
            AuditRecorded = false
        }, ref recordedAuditIds);

        return new JournalReconcileResult(
            EntryId: entry.Id,
            Action: entry.Action,
            ComponentId: entry.ComponentId,
            RepoType: entry.RepoType,
            JobId: entry.JobId,
            JobItemId: entry.JobItemId,
            Status: status,
            PreHead: entry.PreHead,
            CurrentHead: currentHead);
    }

    private void EnsureAuditRecorded(JournalEntry entry, ref HashSet<string>? recordedAuditIds)
    {
        if (entry.AuditRecorded) return;
        recordedAuditIds ??= _audit.ReadReconcileAuditIds();
        if (!recordedAuditIds.Contains(entry.Id) && !_audit.Record(
            action: ReconcileAction,
            componentId: entry.ComponentId,
            repoType: entry.RepoType,
            state: "UNKNOWN",
            preHead: entry.PreHead,
            postHead: entry.CurrentHead,
            ok: false,
            errorCode: BridgeErrorCodes.ReconcileUnknown,
            durationMs: 0,
            actor: "journal-reconciler",
            requestId: entry.Id,
            jobId: entry.JobId,
            jobItemId: entry.JobItemId,
            result: UnknownApplied,
            requireJsonl: true))
            throw new IOException("无法保存恢复审计，请检查审计文件");
        recordedAuditIds.Add(entry.Id);
        if (!_journal.MarkReconcileAuditRecorded(entry))
            throw new IOException("无法确认恢复审计，请检查写前 journal");
    }

    /// <summary>journal 记录的目标路径优先；缺失时按 componentId+repoType 从当前快照解析（只读）。</summary>
    private string? ResolveLocalPath(JournalEntry entry)
    {
        if (!string.IsNullOrWhiteSpace(entry.LocalPath))
        {
            return entry.LocalPath;
        }

        if (_indexProvider is null
            || string.IsNullOrWhiteSpace(entry.ComponentId)
            || string.IsNullOrWhiteSpace(entry.RepoType))
        {
            return null;
        }

        try
        {
            var index = _indexProvider();
            if (index.TryGetRepo(entry.ComponentId, entry.RepoType, out var repo)
                && repo.Repo.IsLocal
                && !string.IsNullOrWhiteSpace(repo.Repo.LocalPath))
            {
                return repo.Repo.LocalPath;
            }
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
        {
            HostLog.Warn($"reconcile 解析仓库路径失败（{ex.GetType().Name}）");
        }

        return null;
    }

    /// <summary>只读 rev-parse HEAD（失败返回 null；不写任何仓库/ref）。</summary>
    private string? ReadCurrentHead(string localPath)
    {
        try
        {
            if (!Directory.Exists(localPath))
            {
                // 目录不存在（DELETE 成功/CLONE 未开始等）：按“无 HEAD”处理。
                return null;
            }

            var result = _git
                .RunAsync(
                    localPath,
                    new[] { "rev-parse", "HEAD" },
                    System.Threading.CancellationToken.None)
                .GetAwaiter()
                .GetResult();
            if (!result.Success)
            {
                return null;
            }

            var head = result.TrimmedStdout;
            return head.Length is > 0 and <= 64 ? head : null;
        }
        catch (Exception ex) when (ex is IOException
            or UnauthorizedAccessException
            or ArgumentException
            or InvalidOperationException
            or NotSupportedException)
        {
            HostLog.Warn($"reconcile 读取 HEAD 失败（{ex.GetType().Name}）");
            return null;
        }
    }
}
