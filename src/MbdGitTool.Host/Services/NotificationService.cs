using System;
using System.Collections.Generic;
using System.Linq;
using MbdGitTool.Core.Contracts;

namespace MbdGitTool.Host.Services;

public sealed class NotificationService
{
    private readonly NotificationStore _store;
    private readonly object _sync = new();
    private readonly string _sessionId = Guid.NewGuid().ToString("N");
    private Dictionary<string, int>? _previousRanks;
    private string? _remoteFailure;

    public NotificationService(NotificationStore store) =>
        _store = store ?? throw new ArgumentNullException(nameof(store));

    public event Action? Changed;

    public void ObserveSnapshot(SnapshotDto snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        if (snapshot.Source == "mock" || snapshot.Freshness?.LocalStale == true) return;

        var current = snapshot.Components.ToDictionary(
            component => component.ComponentId, component => component.SeverityRank,
            StringComparer.OrdinalIgnoreCase);
        var added = false;
        lock (_sync)
        {
            if (_previousRanks is null)
            {
                var existing = current.Count(entry => entry.Value < 14);
                if (existing > 0)
                {
                    added = _store.Add(new NotificationDraft("状态变化", "warn", "首次扫描发现异常状态",
                        $"{existing} 个组件需要关注，请查看工作台。", $"startup:{_sessionId}"));
                }
            }
            else
            {
                var worsened = current.Count(entry =>
                    _previousRanks.TryGetValue(entry.Key, out var previous)
                        ? entry.Value < previous
                        : entry.Value < 14);
                worsened += _previousRanks.Keys.Count(id => !current.ContainsKey(id));
                if (worsened > 0)
                {
                    added = _store.Add(new NotificationDraft("状态变化", "warn", "组件状态发生恶化",
                        $"{worsened} 个组件状态恶化或已消失，请查看工作台。", null));
                }
            }

            _previousRanks = current;
        }
        if (added) PublishChanged();
    }

    public void ObserveJob(JobDto job)
    {
        ArgumentNullException.ThrowIfNull(job);
        if (job.State is not ("SUCCESS" or "PARTIAL" or "FAILED" or "CANCELED" or "INTERRUPTED" or "PREVIEW"))
            return;

        var label = job.State switch
        {
            "SUCCESS" => "完成",
            "PARTIAL" => "部分失败",
            "FAILED" => "失败",
            "CANCELED" => "已取消",
            "INTERRUPTED" => "已中断",
            _ => "预览完成"
        };
        var level = job.State is "SUCCESS" or "PREVIEW" ? "info"
            : job.State is "PARTIAL" or "CANCELED" ? "warn" : "err";
        var detail = job.DryRun || job.State == "PREVIEW"
            ? $"仅预览，未执行写操作；预检 {job.Total} 个仓库。"
            : $"成功 {job.Ok} · 失败 {job.Failed} · 跳过 {job.Skipped}"
                + (job.State == "INTERRUPTED" ? "；结果可能未知，请先人工核对。" : string.Empty);
        if (job.FinishedAt is null)
            detail += "；结束时间未知，显示的是通知恢复时间。";
        if (_store.Add(new NotificationDraft(
                "批量任务", level, $"批量 {job.Kind} {label}", detail, $"job:{job.Id}", job.FinishedAt)))
            PublishChanged();
    }

    public void ObserveRecovery(JournalReconcileResult result)
    {
        ArgumentNullException.ThrowIfNull(result);
        if (result.Status != JournalReconciler.UnknownApplied) return;

        var target = string.IsNullOrWhiteSpace(result.ComponentId)
            ? "未记录组件"
            : result.ComponentId;
        if (!string.IsNullOrWhiteSpace(result.RepoType)) target += "/" + result.RepoType;
        if (_store.Add(new NotificationDraft("崩溃恢复", "err", "上次操作结果未知",
                $"{result.Action} · {target}：请先人工核对仓库状态，再决定是否重试。",
                $"recovery:{result.EntryId}")))
            PublishChanged();
    }

    public void ObserveRemoteFailure(bool authenticationFailure)
    {
        var kind = authenticationFailure ? "auth" : "sync";
        var added = false;
        lock (_sync)
        {
            if (_remoteFailure == kind) return;
            added = _store.Add(authenticationFailure
                ? new NotificationDraft("认证", "err", "远端认证失败",
                    "Token 可能无效或已过期，请检查认证配置。", null)
                : new NotificationDraft("远程同步", "warn", "远端同步失败",
                    "远端数据可能过期，请检查连接后重试。", null));
            _remoteFailure = kind;
        }
        if (added) PublishChanged();
    }

    public void ObserveRemoteSuccess()
    {
        lock (_sync) _remoteFailure = null;
    }

    private void PublishChanged()
    {
        try { Changed?.Invoke(); }
        catch (InvalidOperationException ex) { HostLog.Warn($"通知更新推送失败（{ex.GetType().Name}）"); }
    }
}
