using System;
using System.Collections.Generic;
using System.IO;
using MbdGitTool.Core.Contracts;
using MbdGitTool.Host.Services;
using Xunit;

namespace MbdGitTool.Host.Tests;

public sealed class NotificationServiceTests
{
    [Fact]
    public void SnapshotNotifications_SummarizeExistingAndNewlyWorsenedComponentsOnce()
    {
        using var workspace = new TempWorkspace();
        var database = new AuditDatabase(Path.Combine(workspace.Root, "notifications.db"));
        Assert.True(database.Initialize());
        var store = new NotificationStore(database);
        var service = new NotificationService(store);

        service.ObserveSnapshot(Snapshot("local",
            Component("A", "DIRTY", 8), Component("B", "BEHIND", 6), Component("C", "SYNCED", 14)));
        Assert.Single(store.GetPage(20, 0).Items);
        Assert.Contains("2", store.GetPage(20, 0).Items[0].Detail, StringComparison.Ordinal);

        service.ObserveSnapshot(Snapshot("local",
            Component("A", "DIRTY", 8), Component("B", "BEHIND", 6), Component("C", "SYNCED", 14)));
        Assert.Equal(1, store.GetPage(20, 0).Total);

        service.ObserveSnapshot(Snapshot("local",
            Component("A", "BEHIND", 6), Component("B", "DIRTY", 8), Component("C", "DIVERGED", 4)));
        var page = store.GetPage(20, 0);
        Assert.Equal(2, page.Total);
        Assert.Contains("2", page.Items[0].Detail, StringComparison.Ordinal);
    }

    [Fact]
    public void SnapshotNotifications_IgnoreMockAndStaleSnapshots()
    {
        using var workspace = new TempWorkspace();
        var database = new AuditDatabase(Path.Combine(workspace.Root, "notifications.db"));
        Assert.True(database.Initialize());
        var store = new NotificationStore(database);
        var service = new NotificationService(store);

        service.ObserveSnapshot(Snapshot("mock", Component("A", "DIVERGED", 4)));
        service.ObserveSnapshot(Snapshot("local", true, Component("A", "DIVERGED", 4)));
        Assert.Empty(store.GetPage(20, 0).Items);
        service.ObserveSnapshot(Snapshot("local", Component("A", "DIVERGED", 4)));
        Assert.Single(store.GetPage(20, 0).Items);
    }

    [Fact]
    public void JobNotifications_RecordEachRealTerminalEventOnlyOnce()
    {
        using var workspace = new TempWorkspace();
        var database = new AuditDatabase(Path.Combine(workspace.Root, "notifications.db"));
        Assert.True(database.Initialize());
        var store = new NotificationStore(database);
        var service = new NotificationService(store);
        var job = new JobDto("job-1", "FETCH", "PARTIAL", 2, 1, 1, 0,
            "2026-01-01T00:00:00Z", null, "2026-01-01T00:00:01Z",
            false, false, false, null, Array.Empty<JobItemDto>());

        service.ObserveJob(job with { State = "RUNNING", FinishedAt = null });
        Assert.Empty(store.GetPage(20, 0).Items);
        service.ObserveJob(job);
        service.ObserveJob(job);
        var item = Assert.Single(store.GetPage(20, 0).Items);
        Assert.Equal("warn", item.Level);
        Assert.Contains("失败 1", item.Detail, StringComparison.Ordinal);
        Assert.Equal(DateTimeOffset.Parse(job.FinishedAt!), DateTimeOffset.Parse(item.At));

        var reopenedDatabase = new AuditDatabase(Path.Combine(workspace.Root, "notifications.db"));
        Assert.True(reopenedDatabase.Initialize());
        new NotificationService(new NotificationStore(reopenedDatabase)).ObserveJob(job);
        Assert.Equal(1, store.GetPage(20, 0).Total);
    }

    [Fact]
    public void JobNotifications_ReportWhenLegacyCompletionTimeIsUnknown()
    {
        using var workspace = new TempWorkspace();
        var database = new AuditDatabase(Path.Combine(workspace.Root, "notifications.db"));
        Assert.True(database.Initialize());
        var store = new NotificationStore(database);
        var job = new JobDto("legacy", "FETCH", "FAILED", 1, 0, 1, 0,
            "2026-01-01T00:00:00Z", null, null,
            false, false, false, null, Array.Empty<JobItemDto>());

        new NotificationService(store).ObserveJob(job);

        Assert.Contains("结束时间未知", Assert.Single(store.GetPage(20, 0).Items).Detail, StringComparison.Ordinal);
    }

    [Fact]
    public void JobNotifications_RejectMalformedCompletionTime()
    {
        using var workspace = new TempWorkspace();
        var database = new AuditDatabase(Path.Combine(workspace.Root, "notifications.db"));
        Assert.True(database.Initialize());
        var store = new NotificationStore(database);
        var job = new JobDto("invalid-time", "FETCH", "FAILED", 1, 0, 1, 0,
            "2026-01-01T00:00:00Z", null, "not-a-time",
            false, false, false, null, Array.Empty<JobItemDto>());

        Assert.Throws<InvalidDataException>(() => new NotificationService(store).ObserveJob(job));
        Assert.Empty(store.GetPage(20, 0).Items);
    }

    [Fact]
    public void RemoteNotifications_DeduplicateRepeatedFailureButNotifyAfterRecovery()
    {
        using var workspace = new TempWorkspace();
        var database = new AuditDatabase(Path.Combine(workspace.Root, "notifications.db"));
        Assert.True(database.Initialize());
        var store = new NotificationStore(database);
        var service = new NotificationService(store);

        service.ObserveRemoteFailure(authenticationFailure: true);
        service.ObserveRemoteFailure(authenticationFailure: true);
        Assert.Single(store.GetPage(20, 0).Items);
        service.ObserveRemoteSuccess();
        service.ObserveRemoteFailure(authenticationFailure: true);
        Assert.Equal(2, store.GetPage(20, 0).Total);
        Assert.Contains("认证", store.GetPage(20, 0).Items[0].Title, StringComparison.Ordinal);
    }

    [Fact]
    public void RecoveryNotification_PersistsUnknownSingleRepoOperationOnlyOnce()
    {
        using var workspace = new TempWorkspace();
        var path = Path.Combine(workspace.Root, "notifications.db");
        var database = new AuditDatabase(path);
        Assert.True(database.Initialize());
        var store = new NotificationStore(database);
        var recovery = new JournalReconcileResult("entry-1", "FETCH", "CF100A_Demo", "IMPL",
            null, null, JournalReconciler.UnknownApplied, null, null);

        new NotificationService(store).ObserveRecovery(recovery);
        var reopenedDatabase = new AuditDatabase(path);
        Assert.True(reopenedDatabase.Initialize());
        new NotificationService(new NotificationStore(reopenedDatabase)).ObserveRecovery(recovery);

        var item = Assert.Single(store.GetPage(20, 0).Items);
        Assert.Contains("CF100A_Demo", item.Detail, StringComparison.Ordinal);
        Assert.Contains("人工核对", item.Detail, StringComparison.Ordinal);
    }

    [Fact]
    public void RecoveryNotification_ClearedEventDoesNotReappearAfterRestart()
    {
        using var workspace = new TempWorkspace();
        var path = Path.Combine(workspace.Root, "notifications.db");
        var database = new AuditDatabase(path);
        Assert.True(database.Initialize());
        var store = new NotificationStore(database);
        var recovery = new JournalReconcileResult("entry-1", "FETCH", "CF100A_Demo", "IMPL",
            null, null, JournalReconciler.UnknownApplied, null, null);
        new NotificationService(store).ObserveRecovery(recovery);
        Assert.Equal(1, store.Clear());

        var reopenedDatabase = new AuditDatabase(path);
        Assert.True(reopenedDatabase.Initialize());
        var reopened = new NotificationStore(reopenedDatabase);
        var service = new NotificationService(reopened);
        service.ObserveRecovery(recovery);
        Assert.Empty(reopened.GetPage(20, 0).Items);

        service.ObserveRecovery(recovery with { EntryId = "entry-2" });
        Assert.Single(reopened.GetPage(20, 0).Items);
    }

    private static ComponentDto Component(string id, string state, int rank) =>
        new(id, state, rank, null, null, false, Array.Empty<string>(), Array.Empty<RepoDto>());

    private static SnapshotDto Snapshot(string source, params ComponentDto[] components) =>
        Snapshot(source, false, components);

    private static SnapshotDto Snapshot(string source, bool stale, params ComponentDto[] components) =>
        new(source, null, null, "2026-01-01T00:00:00Z", components,
            Freshness: new FreshnessDto("2026-01-01T00:00:00Z", null, stale, false));
}
