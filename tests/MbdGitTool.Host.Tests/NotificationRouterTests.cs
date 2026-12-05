using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using MbdGitTool.Core.Contracts;
using MbdGitTool.Host.Bridge;
using MbdGitTool.Host.Services;
using Xunit;

namespace MbdGitTool.Host.Tests;

public sealed class NotificationRouterTests
{
    [Fact]
    public async Task Notifications_RouterPagesReadsAndClearsPersistedEntries()
    {
        using var workspace = new TempWorkspace();
        var config = Config(workspace.Root);
        var database = new AuditDatabase(config.DatabasePath);
        Assert.True(database.Initialize());
        var store = new NotificationStore(database);
        for (var i = 0; i < 3; i++)
            Assert.True(store.Add(new NotificationDraft("任务", "warn", $"任务 {i}", "完成", null)));

        using var snapshots = new SnapshotService(config);
        using var router = new HostCommandRouter(config, snapshots);
        var firstResult = await Call(router, "getNotifications", new { limit = 2, offset = 0 });
        Assert.True(firstResult.Ok, firstResult.Error?.Message);
        var first = Assert.IsType<NotificationPageDto>(firstResult.Data);
        Assert.Equal(3, first.Total);
        Assert.Equal(3, first.Unread);
        Assert.Equal(2, first.Items.Count);

        var secondResult = await Call(router, "getNotifications", new { limit = 2, offset = 2 });
        Assert.True(secondResult.Ok, secondResult.Error?.Message);
        Assert.Single(Assert.IsType<NotificationPageDto>(secondResult.Data).Items);

        Assert.True((await Call(router, "markNotificationRead", new { id = first.Items[0].Id })).Ok);
        Assert.Equal(2, store.GetPage(20, 0).Unread);
        Assert.True((await Call(router, "markNotificationRead", new { })).Ok);
        Assert.Equal(0, store.GetPage(20, 0).Unread);
        Assert.True((await Call(router, "clearNotifications", new { })).Ok);
        Assert.Empty(store.GetPage(20, 0).Items);
    }

    [Fact]
    public async Task Notifications_RouterRejectsInvalidPageAndUnknownItem()
    {
        using var workspace = new TempWorkspace();
        var config = Config(workspace.Root);
        using var snapshots = new SnapshotService(config);
        using var router = new HostCommandRouter(config, snapshots);

        var badPage = await Call(router, "getNotifications", new { limit = 201, offset = -1 });
        Assert.False(badPage.Ok);
        Assert.Equal(BridgeErrorCodes.InvalidArgument, badPage.Error!.Code);
        var unknown = await Call(router, "markNotificationRead", new { id = 123 });
        Assert.False(unknown.Ok);
        Assert.Equal(BridgeErrorCodes.NotFound, unknown.Error!.Code);
    }

    [Fact]
    public async Task Notifications_RouterExplicitlyReportsDatabaseFailure()
    {
        using var workspace = new TempWorkspace();
        var blocked = Path.Combine(workspace.Root, "not-a-directory");
        File.WriteAllText(blocked, "occupied");
        var config = Config(workspace.Root) with { DatabasePath = Path.Combine(blocked, "mbd.db") };
        using var snapshots = new SnapshotService(config);
        using var router = new HostCommandRouter(config, snapshots);

        var result = await Call(router, "getNotifications", new { });

        Assert.False(result.Ok);
        Assert.Contains("通知", result.Error!.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Notifications_CorruptPendingQueueIsReportedAndPreserved()
    {
        using var workspace = new TempWorkspace();
        var config = Config(workspace.Root);
        using var snapshots = new SnapshotService(config);
        using var router = new HostCommandRouter(config, snapshots);
        var pendingPath = config.DatabasePath + ".notifications.pending.jsonl";
        File.WriteAllText(pendingPath, "{broken");

        var result = await Call(router, "getNotifications", new { });

        Assert.False(result.Ok);
        Assert.Contains("通知", result.Error!.Message, StringComparison.Ordinal);
        Assert.Equal("{broken", File.ReadAllText(pendingPath));
    }

    [Fact]
    public async Task Notifications_UnknownRecoveryIsPersistedAndDoesNotReappearAfterClear()
    {
        using var workspace = new TempWorkspace();
        var config = Config(workspace.Root);
        var journal = new OperationJournal(config);
        Assert.NotNull(journal.Begin("PUSH", "Demo", "IMPL", null));

        using (var snapshots = new SnapshotService(config))
        using (var router = new HostCommandRouter(config, snapshots))
        {
            await router.StartupReconcile;
            var page = Assert.IsType<NotificationPageDto>(
                (await Call(router, "getNotifications", new { })).Data);
            var item = Assert.Single(page.Items, notification => notification.Type == "崩溃恢复");
            Assert.Contains("人工核对", item.Detail, StringComparison.Ordinal);
            Assert.True((await Call(router, "clearNotifications", new { })).Ok);
        }

        using var secondSnapshots = new SnapshotService(config);
        using var secondRouter = new HostCommandRouter(config, secondSnapshots);
        await secondRouter.StartupReconcile;
        var secondPage = Assert.IsType<NotificationPageDto>(
            (await Call(secondRouter, "getNotifications", new { })).Data);
        Assert.DoesNotContain(secondPage.Items, notification => notification.Type == "崩溃恢复"
            && notification.Detail.Contains("Demo", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("clearNotifications")]
    [InlineData("markNotificationRead")]
    public async Task Notifications_BulkActionsWaitForRecoveryEvents(string method)
    {
        using var workspace = new TempWorkspace();
        var config = Config(workspace.Root);
        var journal = new OperationJournal(config);
        Assert.NotNull(journal.Begin("PUSH", "Demo", "IMPL", null));
        var sync = typeof(OperationJournal).GetField("_sync", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(journal)!;
        using var release = new ManualResetEventSlim();
        var held = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var holder = Task.Run(() =>
        {
            lock (sync)
            {
                held.SetResult();
                release.Wait();
            }
        });
        await held.Task;

        using var snapshots = new SnapshotService(config);
        using var router = new HostCommandRouter(config, snapshots);
        Task<CommandResult>? pending = null;
        try
        {
            pending = Call(router, method, new { });
            Assert.NotSame(pending, await Task.WhenAny(pending, Task.Delay(250)));
        }
        finally
        {
            release.Set();
            await holder;
        }

        Assert.True((await pending!).Ok);
        await router.StartupReconcile;
        var page = Assert.IsType<NotificationPageDto>(
            (await Call(router, "getNotifications", new { })).Data);
        if (method == "clearNotifications")
            Assert.Empty(page.Items);
        else
        {
            Assert.Single(page.Items, item => item.Type == "崩溃恢复");
            Assert.Equal(0, page.Unread);
        }
    }

    [Fact]
    public async Task Notifications_InterruptedJobIsRecordedWithoutAUiEventSink()
    {
        using var workspace = new TempWorkspace();
        var config = Config(workspace.Root);
        var now = DateTime.UtcNow.ToString("O");
        new JobStore(config).Save(new[]
        {
            new StoredJob(
                "interrupted-job", "FETCH", "RUNNING", now, now, null,
                new[] { new StoredJobItem("Demo", "IMPL", "Demo_Impl", "RUNNING",
                    now, null, null, null, null, null, null) },
                new StoredJobArguments(null, null, null, false, false, false, false, false, false, null),
                "tester", "request")
        });

        using var snapshots = new SnapshotService(config);
        using var router = new HostCommandRouter(config, snapshots);
        await router.StartupReconcile;
        Assert.True((await Call(router, "getJobs", new { })).Ok);
        var page = Assert.IsType<NotificationPageDto>(
            (await Call(router, "getNotifications", new { })).Data);
        var item = Assert.Single(page.Items, notification => notification.Type == "批量任务");
        Assert.Contains("人工核对", item.Detail, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Notifications_CompletedJobIsRecoveredAfterCrashBeforeNotification()
    {
        using var workspace = new TempWorkspace();
        var config = Config(workspace.Root);
        const string now = "2026-01-01T00:00:01Z";
        new JobStore(config).Save(new[]
        {
            new StoredJob(
                "finished-before-crash", "FETCH", "PARTIAL", now, now, now,
                new[]
                {
                    new StoredJobItem("Demo", "IMPL", "Demo_Impl", "OK",
                        now, now, null, null, null, null, null),
                    new StoredJobItem("Demo", "SIL", "Demo_SIL", "FAILED",
                        now, now, "E_GIT_FAILED", "failed", null, null, null)
                },
                new StoredJobArguments(null, null, null, false, false, false, false, false, false, null),
                "tester", "request", RecoveryNotificationPending: true)
        });

        using (var snapshots = new SnapshotService(config))
        using (var router = new HostCommandRouter(config, snapshots))
        {
            await router.StartupReconcile;
            var page = Assert.IsType<NotificationPageDto>(
                (await Call(router, "getNotifications", new { })).Data);
            var item = Assert.Single(page.Items, notification => notification.Type == "批量任务");
            Assert.Contains("失败 1", item.Detail, StringComparison.Ordinal);
            Assert.Equal(DateTimeOffset.Parse(now), DateTimeOffset.Parse(item.At));
            Assert.True((await Call(router, "clearNotifications", new { })).Ok);
        }

        using var replacementSnapshots = new SnapshotService(config);
        using var replacement = new HostCommandRouter(config, replacementSnapshots);
        await replacement.StartupReconcile;
        var cleared = Assert.IsType<NotificationPageDto>(
            (await Call(replacement, "getNotifications", new { })).Data);
        Assert.DoesNotContain(cleared.Items, notification => notification.Type == "批量任务");
    }

    [Fact]
    public async Task Notifications_DeliveredTerminalJobIsAcknowledgedAndStaysCleared()
    {
        using var workspace = new TempWorkspace();
        var root = workspace.Dir("workspace");
        var config = Config(workspace.Root) with { WorkspaceRoot = root };
        var store = new JobStore(config);
        using (var snapshots = new SnapshotService(config))
        using (var router = new HostCommandRouter(config, snapshots))
        {
            await snapshots.RefreshAsync(CancellationToken.None);
            var submitted = await Call(router, "runBatch", new
            {
                kind = "FETCH", componentIds = new[] { "missing" }, repoTypes = new[] { "IMPL" }
            });
            Assert.True(submitted.Ok, submitted.Error?.Message);
            var id = Assert.IsType<RunBatchResultDto>(submitted.Data).JobId;
            await WaitForNotification(router, "批量任务");
            var deadline = DateTime.UtcNow.AddSeconds(5);
            while (DateTime.UtcNow < deadline && store.Load().Single(job => job.Id == id).RecoveryNotificationPending)
                await Task.Delay(20);
            Assert.False(Assert.Single(store.Load(), job => job.Id == id).RecoveryNotificationPending);
            Assert.True((await Call(router, "clearNotifications", new { })).Ok);
        }

        using var replacementSnapshots = new SnapshotService(config);
        using var replacement = new HostCommandRouter(config, replacementSnapshots);
        var page = await Call(replacement, "getNotifications", new { });
        Assert.True(page.Ok, page.Error?.Message);
        Assert.DoesNotContain(Assert.IsType<NotificationPageDto>(page.Data).Items,
            notification => notification.Type == "批量任务");
    }

    [Fact]
    public async Task Notifications_TerminalStateIsPersistedBeforeNotificationDelivery()
    {
        using var workspace = new TempWorkspace();
        var root = workspace.Dir("workspace");
        var config = Config(workspace.Root) with { WorkspaceRoot = root };
        var store = new JobStore(config);
        using (var snapshots = new SnapshotService(config))
        using (var engine = new JobEngine(config, snapshots))
        {
            await snapshots.RefreshAsync(CancellationToken.None);
            var observed = new TaskCompletionSource<StoredJob>(TaskCreationOptions.RunContinuationsAsynchronously);
            engine.EventSink = payload =>
            {
                if (payload is not JobUpdatedEventDto update || update.State != "SUCCESS") return;
                observed.TrySetResult(Assert.Single(store.Load(), job => job.Id == update.JobId));
                throw new IOException("injected notification delivery failure");
            };

            var result = engine.RunBatch(new RunBatchParams("FETCH", new[] { "missing" }, new[] { "IMPL" }));
            Assert.True(result.Ok, result.Error?.Message);
            var saved = await observed.Task.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.True(saved.RecoveryNotificationPending);
        }

        using var replacementSnapshots = new SnapshotService(config);
        using var replacement = new HostCommandRouter(config, replacementSnapshots);
        var recovered = await Call(replacement, "getNotifications", new { });
        Assert.True(recovered.Ok, recovered.Error?.Message);
        Assert.Single(Assert.IsType<NotificationPageDto>(recovered.Data).Items,
            notification => notification.Type == "批量任务");
    }

    [Theory]
    [InlineData("getNotifications")]
    [InlineData("clearNotifications")]
    public async Task Notifications_ConcurrentRequestWaitsForTerminalDelivery(string method)
    {
        using var workspace = new TempWorkspace();
        var root = workspace.Dir("workspace");
        var config = Config(workspace.Root) with { WorkspaceRoot = root };
        using var snapshots = new SnapshotService(config);
        using var router = new HostCommandRouter(config, snapshots);
        await router.StartupReconcile;
        await snapshots.RefreshAsync(CancellationToken.None);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim();
        router.EventSink = payload =>
        {
            var value = JsonSerializer.SerializeToElement(payload);
            if (value.TryGetProperty("event", out var name) && name.GetString() == "NOTIFICATIONS_UPDATED")
            {
                entered.TrySetResult();
                release.Wait(TimeSpan.FromSeconds(10));
            }
        };

        try
        {
            var submission = Task.Run(() => Call(router, "runBatch", new
            {
                kind = "FETCH", componentIds = new[] { "missing" }, repoTypes = new[] { "IMPL" }
            }));
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
            var request = Task.Run(() => Call(router, method, new { }));
            await Task.WhenAny(request, Task.Delay(500));
            release.Set();

            var submitted = await submission.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.True(submitted.Ok, submitted.Error?.Message);
            var response = await request.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.True(response.Ok, response.Error?.Message);
            if (method == "getNotifications")
                Assert.Contains(Assert.IsType<NotificationPageDto>(response.Data).Items,
                    notification => notification.Type == "批量任务");
            else
            {
                var page = await Call(router, "getNotifications", new { });
                Assert.True(page.Ok, page.Error?.Message);
                Assert.DoesNotContain(Assert.IsType<NotificationPageDto>(page.Data).Items,
                    notification => notification.Type == "批量任务");
            }
        }
        finally
        {
            release.Set();
        }
    }

    [Fact]
    public async Task Notifications_QueuedCancellationIsPersistedBeforeNotificationDelivery()
    {
        using var workspace = new TempWorkspace();
        var root = workspace.Dir("workspace");
        Directory.CreateDirectory(Path.Combine(root, "Demo_Impl", ".git"));
        var config = Config(workspace.Root) with { WorkspaceRoot = root };
        var store = new JobStore(config);
        var git = new BlockingGit();
        using (var snapshots = new SnapshotService(config, new LocalScanner(git)))
        using (var engine = new JobEngine(config, snapshots, git))
        {
            string? queuedId = null;
            StoredJob? observed = null;
            engine.EventSink = payload =>
            {
                if (payload is not JobUpdatedEventDto update || update.JobId != queuedId || update.State != "CANCELED")
                    return;
                observed = Assert.Single(store.Load(), job => job.Id == queuedId);
                throw new IOException("injected notification delivery failure");
            };
            var args = new RunBatchParams("FETCH", new[] { "Demo" }, new[] { "IMPL" });
            Assert.True(engine.RunBatch(args).Ok);
            await git.Entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
            queuedId = Assert.IsType<RunBatchResultDto>(engine.RunBatch(args).Data).JobId;

            var canceled = engine.CancelJob(new CancelJobParams(queuedId));

            Assert.True(canceled.Ok, canceled.Error?.Message);
            Assert.NotNull(observed);
            Assert.True(observed!.RecoveryNotificationPending);
        }
    }

    [Fact]
    public async Task Notifications_QueuedCancellationReportsPersistenceFailure()
    {
        using var workspace = new TempWorkspace();
        var root = workspace.Dir("workspace");
        Directory.CreateDirectory(Path.Combine(root, "Demo_Impl", ".git"));
        var config = Config(workspace.Root) with { WorkspaceRoot = root };
        var store = new JobStore(config);
        var git = new BlockingGit();
        using var snapshots = new SnapshotService(config, new LocalScanner(git));
        using var engine = new JobEngine(config, snapshots, git);
        var args = new RunBatchParams("FETCH", new[] { "Demo" }, new[] { "IMPL" });
        Assert.True(engine.RunBatch(args).Ok);
        await git.Entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        var queuedId = Assert.IsType<RunBatchResultDto>(engine.RunBatch(args).Data).JobId;
        using var held = new FileStream(store.FilePath, FileMode.Open, FileAccess.Read, FileShare.Read);

        var canceled = engine.CancelJob(new CancelJobParams(queuedId));

        Assert.False(canceled.Ok);
        Assert.Equal(BridgeErrorCodes.IoError, canceled.Error!.Code);
        var visible = Assert.IsType<JobDto>(engine.GetJob(new GetJobParams(queuedId)).Data);
        Assert.Equal("CANCELED", visible.State);
        Assert.Contains("保存", visible.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Notifications_PendingTerminalJobSurvivesHistoryRetention()
    {
        using var workspace = new TempWorkspace();
        var config = Config(workspace.Root);
        var now = DateTime.UtcNow.ToString("O");
        var item = new StoredJobItem("Demo", "IMPL", "Demo_Impl", "OK", now, now, null, null, null, null, null);
        StoredJob Job(string id, bool pending = false) =>
            new(id, "FETCH", "SUCCESS", now, now, now, new[] { item }, null, null, null,
                RecoveryNotificationPending: pending);
        var jobs = new[] { Job("pending", pending: true) }
            .Concat(Enumerable.Range(0, JobStore.MaxJobs + 1).Select(index => Job($"new-{index}")))
            .ToArray();

        var store = new JobStore(config);
        Assert.True(store.TrySave(jobs));

        Assert.Contains(store.Load(), job => job.Id == "pending");
        using var snapshots = new SnapshotService(config);
        using var engine = new JobEngine(config, snapshots);
        var first = Assert.IsType<JobsDto>(engine.GetJobs(new GetJobsParams(200, 0)).Data);
        var second = Assert.IsType<JobsDto>(engine.GetJobs(new GetJobsParams(200, 200)).Data);
        Assert.Contains(first.Jobs.Concat(second.Jobs), job => job.Id == "pending");
    }

    [Fact]
    public async Task Notifications_FailedDeliveryKeepsTerminalEventForRetry()
    {
        using var workspace = new TempWorkspace();
        var blocked = Path.Combine(workspace.Root, "blocked");
        File.WriteAllText(blocked, "occupied");
        var config = Config(workspace.Root) with { DatabasePath = Path.Combine(blocked, "mbd.db") };
        var now = DateTime.UtcNow.ToString("O");
        var item = new StoredJobItem("Demo", "IMPL", "Demo_Impl", "OK", now, now, null, null, null, null, null);
        var store = new JobStore(config);
        Assert.True(store.TrySave(new[]
        {
            new StoredJob("pending", "FETCH", "SUCCESS", now, now, now, new[] { item }, null, null, null,
                RecoveryNotificationPending: true)
        }));

        using (var snapshots = new SnapshotService(config))
        using (var router = new HostCommandRouter(config, snapshots))
        {
            Assert.True((await Call(router, "getJobs", new { })).Ok);
            Assert.False((await Call(router, "getNotifications", new { })).Ok);
            Assert.True(Assert.Single(store.Load()).RecoveryNotificationPending);
        }

        File.Delete(blocked);
        Directory.CreateDirectory(blocked);
        using var replacementSnapshots = new SnapshotService(config);
        using var replacement = new HostCommandRouter(config, replacementSnapshots);
        var recovered = await Call(replacement, "getNotifications", new { });
        Assert.True(recovered.Ok, recovered.Error?.Message);
        Assert.Single(Assert.IsType<NotificationPageDto>(recovered.Data).Items,
            notification => notification.Type == "批量任务");
    }

    [Fact]
    public async Task Notifications_FailedTerminalDeliveryRecoversWithoutRestart()
    {
        using var workspace = new TempWorkspace();
        var blocked = Path.Combine(workspace.Root, "blocked");
        File.WriteAllText(blocked, "occupied");
        var config = Config(workspace.Root) with { DatabasePath = Path.Combine(blocked, "mbd.db") };
        var now = DateTime.UtcNow.ToString("O");
        var item = new StoredJobItem("Demo", "IMPL", "Demo_Impl", "OK", now, now, null, null, null, null, null);
        var store = new JobStore(config);
        Assert.True(store.TrySave(new[]
        {
            new StoredJob("pending", "FETCH", "SUCCESS", now, now, now, new[] { item }, null, null, null,
                RecoveryNotificationPending: true)
        }));

        using var snapshots = new SnapshotService(config);
        using var router = new HostCommandRouter(config, snapshots);
        var unavailable = await Call(router, "getNotifications", new { });
        Assert.False(unavailable.Ok);
        Assert.True(Assert.Single(store.Load()).RecoveryNotificationPending);

        File.Delete(blocked);
        Directory.CreateDirectory(blocked);
        var recovered = await Call(router, "getNotifications", new { });

        Assert.True(recovered.Ok, recovered.Error?.Message);
        Assert.Single(Assert.IsType<NotificationPageDto>(recovered.Data).Items,
            notification => notification.Type == "批量任务");
        Assert.False(Assert.Single(store.Load()).RecoveryNotificationPending);
    }

    [Fact]
    public async Task Notifications_FailedAcknowledgementDoesNotRestoreClearedEvent()
    {
        using var workspace = new TempWorkspace();
        var config = Config(workspace.Root);
        var now = DateTime.UtcNow.ToString("O");
        var item = new StoredJobItem("Demo", "IMPL", "Demo_Impl", "OK", now, now, null, null, null, null, null);
        var store = new JobStore(config);
        Assert.True(store.TrySave(new[]
        {
            new StoredJob("pending", "FETCH", "SUCCESS", now, now, now, new[] { item }, null, null, null,
                RecoveryNotificationPending: true)
        }));

        using (var held = new FileStream(store.FilePath, FileMode.Open, FileAccess.Read, FileShare.Read))
        using (var snapshots = new SnapshotService(config))
        using (var router = new HostCommandRouter(config, snapshots))
        {
            var delivered = await Call(router, "getNotifications", new { });
            Assert.True(delivered.Ok, delivered.Error?.Message);
            Assert.Single(Assert.IsType<NotificationPageDto>(delivered.Data).Items,
                notification => notification.Type == "批量任务");
            Assert.True(Assert.Single(store.Load()).RecoveryNotificationPending);
            Assert.True((await Call(router, "clearNotifications", new { })).Ok);
        }

        using var replacementSnapshots = new SnapshotService(config);
        using var replacement = new HostCommandRouter(config, replacementSnapshots);
        var recovered = await Call(replacement, "getNotifications", new { });
        Assert.True(recovered.Ok, recovered.Error?.Message);
        Assert.DoesNotContain(Assert.IsType<NotificationPageDto>(recovered.Data).Items,
            notification => notification.Type == "批量任务");
        Assert.False(Assert.Single(store.Load()).RecoveryNotificationPending);
    }

    [Fact]
    public async Task Notifications_ClearIncludesPendingTerminalEvents()
    {
        using var workspace = new TempWorkspace();
        var config = Config(workspace.Root);
        var now = DateTime.UtcNow.ToString("O");
        var item = new StoredJobItem("Demo", "IMPL", "Demo_Impl", "OK", now, now, null, null, null, null, null);
        Assert.True(new JobStore(config).TrySave(new[]
        {
            new StoredJob("pending", "FETCH", "SUCCESS", now, now, now, new[] { item }, null, null, null,
                RecoveryNotificationPending: true)
        }));

        using (var snapshots = new SnapshotService(config))
        using (var router = new HostCommandRouter(config, snapshots))
            Assert.True((await Call(router, "clearNotifications", new { })).Ok);

        using var replacementSnapshots = new SnapshotService(config);
        using var replacement = new HostCommandRouter(config, replacementSnapshots);
        var page = await Call(replacement, "getNotifications", new { });
        Assert.True(page.Ok, page.Error?.Message);
        Assert.DoesNotContain(Assert.IsType<NotificationPageDto>(page.Data).Items,
            notification => notification.Type == "批量任务");
    }

    [Fact]
    public async Task Notifications_AuthenticationFailureIsPersistedFromRemoteSync()
    {
        using var workspace = new TempWorkspace();
        var config = Config(workspace.Root) with
        {
            WorkspaceRoot = workspace.Root,
            GiteaBaseUrl = "https://example.invalid",
            GiteaOrg = "test",
            GiteaToken = "test-only-token"
        };
        using var http = new HttpClient(new UnauthorizedHandler());
        using var snapshots = new SnapshotService(config, scanner: null, remoteHttp: http);
        using var router = new HostCommandRouter(config, snapshots);

        await snapshots.RefreshAsync(CancellationToken.None);
        var page = await WaitForNotification(router, "认证");

        Assert.Contains(page.Items, notification => notification.Type == "认证"
            && notification.Title.Contains("认证失败", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Notifications_AuthenticationFailureFromConnectionTestIsPersisted()
    {
        using var workspace = new TempWorkspace();
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var respond = Task.Run(async () =>
        {
            using var client = await listener.AcceptTcpClientAsync(timeout.Token);
            await using var stream = client.GetStream();
            var buffer = new byte[4096];
            Assert.True(await stream.ReadAsync(buffer, timeout.Token) > 0);
            var response = Encoding.ASCII.GetBytes("HTTP/1.1 401 Unauthorized\r\nContent-Length: 0\r\nConnection: close\r\n\r\n");
            await stream.WriteAsync(response, timeout.Token);
        });
        var config = Config(workspace.Root) with
        {
            GiteaBaseUrl = $"http://127.0.0.1:{port}",
            GiteaOrg = "test",
            GiteaToken = "test-only-token",
            AllowInsecureHttp = true
        };
        using var snapshots = new SnapshotService(config);
        using var router = new HostCommandRouter(config, snapshots);

        var result = await Call(router, "testGitea", new { allowInsecureHttp = true });
        await respond;

        Assert.False(result.Ok);
        Assert.Equal(BridgeErrorCodes.AuthFailed, result.Error!.Code);
        var page = Assert.IsType<NotificationPageDto>(
            (await Call(router, "getNotifications", new { })).Data);
        Assert.Contains(page.Items, notification => notification.Type == "认证"
            && notification.Title.Contains("认证失败", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Notifications_FirstRealSnapshotAggregatesExistingProblems()
    {
        using var fixture = GitRemoteFixture.Create();
        var config = Config(fixture.Root) with { WorkspaceRoot = fixture.Root };
        using var snapshots = new SnapshotService(config);
        using var router = new HostCommandRouter(config, snapshots);

        await snapshots.RefreshAsync(CancellationToken.None);
        var page = await WaitForNotification(router, "状态变化");

        Assert.Single(page.Items, notification => notification.Title == "首次扫描发现异常状态");
    }

    private static async Task<NotificationPageDto> WaitForNotification(HostCommandRouter router, string type)
    {
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (DateTime.UtcNow < deadline)
        {
            var result = await Call(router, "getNotifications", new { });
            Assert.True(result.Ok, result.Error?.Message);
            var page = Assert.IsType<NotificationPageDto>(result.Data);
            if (page.Items.Any(item => item.Type == type)) return page;
            await Task.Delay(20);
        }
        throw new TimeoutException($"未收到 {type} 通知");
    }

    private sealed class UnauthorizedHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.Unauthorized));
    }

    private sealed class BlockingGit : GitCli
    {
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override async Task<GitResult> RunAsync(string workingDirectory, IReadOnlyList<string> arguments,
            CancellationToken cancellationToken = default, TimeSpan? timeout = null,
            IReadOnlyDictionary<string, string>? extraEnvironment = null)
        {
            Entered.TrySetResult();
            try
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            }
            catch (OperationCanceledException)
            {
                return GitResult.Cancelled();
            }
            throw new InvalidOperationException("The controlled Git operation unexpectedly completed.");
        }
    }

    private static AppConfig Config(string root) => TestAudit.NewConfig() with
    {
        AuditRoot = Path.Combine(root, "audit"),
        JobsRoot = Path.Combine(root, "jobs"),
        JournalRoot = Path.Combine(root, "journal"),
        DatabasePath = Path.Combine(root, "db", "mbd.db"),
        ExportsRoot = Path.Combine(root, "exports")
    };

    private static Task<CommandResult> Call(HostCommandRouter router, string method, object parameters) =>
        router.DispatchAsync(method, JsonSerializer.SerializeToElement(parameters), CancellationToken.None);
}
