using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using MbdGitTool.Core.Contracts;
using MbdGitTool.Host.Bridge;
using MbdGitTool.Host.Services;
using Xunit;

namespace MbdGitTool.Host.Tests;

public sealed class JobItemPagingTests
{
    private static readonly JsonSerializerOptions WebJson = new(JsonSerializerDefaults.Web);

    [Fact]
    public async Task OversizedJob_IsDeliveredInOrderedBoundedPages()
    {
        using var sandbox = new TempWorkspace();
        var config = Config(sandbox);
        var items = Enumerable.Range(0, 800)
            .Select(index => Item($"component-{index}", new string('故', 500)))
            .ToArray();
        var large = Job("large", items);
        Assert.True(new JobStore(config).TrySave(new[] { Job("older", new[] { Item("older", "") }), large }));
        using var snapshots = new SnapshotService(config);
        using var router = new HostCommandRouter(config, snapshots);
        await router.StartupRetention;

        var whole = await Call(router, "getJobs", new { limit = 1, offset = 0, segment = "history" });
        Assert.True(whole.Ok, whole.Error?.Message);
        Assert.True(JsonSerializer.Serialize(new { id = "test", ok = true, data = whole.Data }, WebJson).Length
            > HostCommandRouter.MaxResponseBytes);

        var received = new List<string>();
        string? snapshotId = null;
        var itemOffset = 0;
        var pages = 0;
        while (true)
        {
            var result = await Call(router, "getJobsItemPage",
                new { snapshotId, offset = 0, segment = "history", itemOffset, itemLimit = 100 });
            Assert.True(result.Ok, result.Error?.Message);
            Assert.True(JsonSerializer.Serialize(new { id = Guid.NewGuid().ToString(), ok = true, data = result.Data }, WebJson).Length
                <= HostCommandRouter.MaxResponseBytes);
            var page = JsonSerializer.SerializeToElement(result.Data, WebJson);
            var currentId = page.GetProperty("snapshotId").GetString();
            if (snapshotId is not null) Assert.Equal(snapshotId, currentId);
            snapshotId = currentId;
            Assert.Equal(2, page.GetProperty("total").GetInt32());
            Assert.Equal(1, page.GetProperty("nextOffset").GetInt32());
            Assert.Equal(0, page.GetProperty("activeTotal").GetInt32());
            Assert.Equal(2, page.GetProperty("historyTotal").GetInt32());
            Assert.Equal(itemOffset, page.GetProperty("itemOffset").GetInt32());
            var job = page.GetProperty("job");
            Assert.Equal("large", job.GetProperty("id").GetString());
            Assert.Equal(items.Length, job.GetProperty("total").GetInt32());
            foreach (var item in job.GetProperty("items").EnumerateArray())
            {
                received.Add(item.GetProperty("componentId").GetString()!);
                Assert.Equal(new string('故', 500), item.GetProperty("message").GetString());
            }
            pages++;
            var next = page.GetProperty("nextItemOffset");
            if (next.ValueKind == JsonValueKind.Null) break;
            itemOffset = next.GetInt32();
            Assert.Equal(received.Count, itemOffset);
        }

        Assert.True(pages > 1);
        Assert.Equal(items.Select(item => item.ComponentId), received);
    }

    [Fact]
    public async Task ItemPages_RejectOutOfOrderAndSupersededTransfers()
    {
        using var sandbox = new TempWorkspace();
        var config = Config(sandbox);
        Assert.True(new JobStore(config).TrySave(new[] { Job("job", new[] { Item("a", ""), Item("b", "") }) }));
        using var snapshots = new SnapshotService(config);
        using var router = new HostCommandRouter(config, snapshots);
        await router.StartupRetention;

        var first = await Call(router, "getJobsItemPage", new { offset = 0, segment = "history", itemOffset = 0, itemLimit = 1 });
        Assert.True(first.Ok, first.Error?.Message);
        var id = JsonSerializer.SerializeToElement(first.Data, WebJson).GetProperty("snapshotId").GetString();
        var outOfOrder = await Call(router, "getJobsItemPage", new { snapshotId = id, offset = 0, segment = "history", itemOffset = 0, itemLimit = 1 });
        Assert.Equal(BridgeErrorCodes.InvalidArgument, outOfOrder.Error?.Code);

        var second = await Call(router, "getJobsItemPage", new { offset = 0, segment = "history", itemOffset = 0, itemLimit = 1 });
        Assert.True(second.Ok, second.Error?.Message);
        var stale = await Call(router, "getJobsItemPage", new { snapshotId = id, offset = 0, segment = "history", itemOffset = 1, itemLimit = 1 });
        Assert.Equal(BridgeErrorCodes.ConcurrentChange, stale.Error?.Code);
    }

    [Fact]
    public async Task ItemPages_ShrinkAnOversizedRequestedPage()
    {
        using var sandbox = new TempWorkspace();
        var config = Config(sandbox);
        var items = Enumerable.Range(0, 100).Select(index => Item($"component-{index}", new string('故', 2500))).ToArray();
        Assert.True(new JobStore(config).TrySave(new[] { Job("large", items) }));
        using var snapshots = new SnapshotService(config);
        using var router = new HostCommandRouter(config, snapshots);
        await router.StartupRetention;

        var result = await Call(router, "getJobsItemPage", new { offset = 0, segment = "history", itemOffset = 0, itemLimit = 100 });
        Assert.True(result.Ok, result.Error?.Message);
        var page = JsonSerializer.SerializeToElement(result.Data, WebJson);
        var count = page.GetProperty("job").GetProperty("items").GetArrayLength();
        Assert.InRange(count, 1, 99);
        Assert.Equal(count, page.GetProperty("nextItemOffset").GetInt32());
        Assert.True(JsonSerializer.Serialize(new { id = "test", ok = true, data = result.Data }, WebJson).Length
            <= HostCommandRouter.MaxResponseBytes);
    }

    [Fact]
    public async Task ItemPages_RejectAnIndividuallyOversizedItem()
    {
        using var sandbox = new TempWorkspace();
        var config = Config(sandbox);
        Assert.True(new JobStore(config).TrySave(new[]
        {
            Job("huge", new[] { Item("large", new string('x', HostCommandRouter.MaxResponseBytes)) })
        }));
        using var snapshots = new SnapshotService(config);
        using var router = new HostCommandRouter(config, snapshots);
        await router.StartupRetention;

        var result = await Call(router, "getJobsItemPage", new { offset = 0, segment = "history", itemOffset = 0, itemLimit = 100 });
        Assert.Equal(BridgeErrorCodes.ResponseTooLarge, result.Error?.Code);
    }

    private static AppConfig Config(TempWorkspace sandbox) => new()
    {
        WorkspaceRoot = sandbox.Dir("workspace"),
        JobsRoot = sandbox.Dir("jobs"),
        AuditRoot = sandbox.Dir("audit"),
        JournalRoot = sandbox.Dir("journal"),
        DatabasePath = Path.Combine(sandbox.Root, "db", "mbd.db"),
        ExportsRoot = sandbox.Dir("exports")
    };

    private static StoredJob Job(string id, IReadOnlyList<StoredJobItem> items) =>
        new(id, "FETCH", "INTERRUPTED", DateTime.UtcNow.ToString("O"), null, null, items, null, null, null);

    private static StoredJobItem Item(string id, string message) =>
        new(id, "IMPL", id, "INTERRUPTED", null, null, "UNKNOWN_APPLIED", message, null, null, null);

    private static Task<CommandResult> Call(HostCommandRouter router, string method, object parameters) =>
        router.DispatchAsync(method, JsonSerializer.SerializeToElement(parameters, WebJson), CancellationToken.None);
}
