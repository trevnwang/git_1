using System;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using MbdGitTool.Core.Contracts;
using MbdGitTool.Host.Bridge;
using MbdGitTool.Host.Services;
using Microsoft.Data.Sqlite;

namespace MbdGitTool.Host.Tests;

public sealed class HostCommandRouterTests
{
    private static readonly JsonSerializerOptions WebJson = new(JsonSerializerDefaults.Web);

    [Fact]
    public async Task Dispatch_UnknownMethod_ReturnsUnknownMethod()
    {
        using var router = CreateMockRouter();

        var result = await CallAsync(router, "getNothing", null);

        Assert.False(result.Ok);
        Assert.Equal(BridgeErrorCodes.UnknownMethod, result.Error!.Code);
    }

    [Fact]
    public async Task Dispatch_GetSnapshot_MockSourceAndOptionalFields()
    {
        using var router = CreateMockRouter();

        var result = await CallAsync(router, "getSnapshot", null);

        Assert.True(result.Ok);
        var snapshot = Assert.IsType<SnapshotDto>(result.Data);
        Assert.Equal("mock", snapshot.Source);
        Assert.NotEmpty(snapshot.Components);
        Assert.NotNull(snapshot.Counts);
        Assert.NotNull(snapshot.Freshness);
        Assert.NotNull(snapshot.Capabilities);
        Assert.True(snapshot.Capabilities!.RepoActions);
    }

    [Fact]
    public async Task StopManage_ProjectsAllFourRepositoriesIntoUnmanagedFolderTree()
    {
        using var workspace = new TempWorkspace();
        const string componentId = "CF100A_IgnoreMe";
        var repoNames = new[] { "Design", "Impl", "MIL", "SIL" }
            .Select(type => $"{componentId}_{type}")
            .ToArray();
        foreach (var repoName in repoNames)
        {
            var repo = workspace.Dir(repoName);
            TestGit.InitRepo(repo);
            TestGit.Run(repo, "remote", "add", "origin",
                $"https://gitea.example.test/RTCRepos/{repoName}.git");
        }

        var config = TestAudit.NewConfig(workspace.Root);
        using var snapshots = new SnapshotService(config);
        using var router = new HostCommandRouter(config, snapshots, new RecordingLauncher());

        var before = Assert.IsType<SnapshotDto>((await CallAsync(router, "getSnapshot", null)).Data);
        Assert.Contains(before.Components, component => component.ComponentId == componentId);
        var initialTree = Assert.IsType<WorkspaceTreeDto>(
            (await CallAsync(router, "getWorkspaceTree", new { path = string.Empty })).Data);
        Assert.Contains(initialTree.Entries, node => node.Kind == "COMPONENT" && node.Name == componentId);

        var ignored = await CallAsync(router, "unbindComponent", new { componentId, mode = "STOP_MANAGE" });
        Assert.True(ignored.Ok, ignored.Error?.Message);

        var after = Assert.IsType<SnapshotDto>((await CallAsync(router, "getSnapshot", null)).Data);
        Assert.DoesNotContain(after.Components, component => component.ComponentId == componentId);
        var tree = Assert.IsType<WorkspaceTreeDto>(
            (await CallAsync(router, "getWorkspaceTree", new { path = string.Empty })).Data);
        Assert.DoesNotContain(tree.Entries, node => node.Kind == "COMPONENT" && node.Name == componentId);
        var unmanaged = Assert.Single(tree.Entries, node => node.Kind == "UNBOUND_GROUP");
        foreach (var repoName in repoNames)
        {
            Assert.Contains(unmanaged.Children!, node => node.Name == repoName);
            Assert.True(Directory.Exists(Path.Combine(workspace.Root, repoName)));
        }
    }

    [Fact]
    public void IsManaged_FailsClosedWhenManagementStateCannotBeRead()
    {
        using var workspace = new TempWorkspace();
        var config = TestAudit.NewConfig(workspace.Root);
        var management = new ComponentManagementService(config);
        Assert.True(management.Database.Available);

        using (var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = config.DatabasePath
        }.ToString()))
        {
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = "DROP TABLE component_management;";
            command.ExecuteNonQuery();
        }

        Assert.Throws<InvalidOperationException>(() => management.IsManaged("CF100A_IgnoreMe"));
        Assert.Throws<InvalidOperationException>(() => management.HiddenComponentIds());
    }

    [Fact]
    public async Task ManagementStartGate_LinearizesItemStartAgainstStopManage()
    {
        using var workspace = new TempWorkspace();
        var management = new ComponentManagementService(TestAudit.NewConfig(workspace.Root));
        const string componentId = "CF100A_IgnoreMe";
        var startEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseStart = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var startTask = Task.Run(() => management.TryRunIfManaged(componentId, () =>
        {
            startEntered.TrySetResult();
            releaseStart.Task.GetAwaiter().GetResult();
        }));

        await startEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var stopAttempted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var stopTask = Task.Run(() =>
        {
            stopAttempted.TrySetResult();
            return management.StopManage(componentId);
        });
        await stopAttempted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await Task.Delay(50);
        Assert.False(stopTask.IsCompleted);

        releaseStart.TrySetResult();
        Assert.True(await startTask);
        Assert.True((await stopTask).Ok);
        Assert.False(management.IsManaged(componentId));

        var invokedAfterStop = false;
        Assert.False(management.TryRunIfManaged(componentId, () => invokedAfterStop = true));
        Assert.False(invokedAfterStop);
    }

    [Fact]
    public async Task StoppedComponent_RejectsHostWriteRoutesBeforeEnqueueOrMutation()
    {
        using var fixture = GitRemoteFixture.Create();
        const string componentId = "CF100A_Demo";

        var config = TestAudit.NewConfig(fixture.Root);
        using var snapshots = new SnapshotService(config);
        using var router = new HostCommandRouter(config, snapshots, new RecordingLauncher());
        await CallAsync(router, "getSnapshot", null);

        var review = await CallAsync(router, "beginPullReview", new
        {
            componentIds = new[] { componentId },
            repoTypes = new[] { "IMPL" }
        });
        Assert.True(review.Ok, review.Error?.Message);
        var reviewId = JsonSerializer.SerializeToElement(review.Data, WebJson).GetProperty("reviewId").GetString()!;

        var create = await CallAsync(router, "runBatch", new
        {
            kind = "CREATE",
            componentIds = new[] { componentId },
            repoTypes = new[] { "IMPL" },
            args = new { branch = "feature/ignore-guard", confirm = true }
        });
        Assert.True(create.Ok, create.Error?.Message);
        var createJobId = Assert.IsType<RunBatchResultDto>(create.Data).JobId;
        var createJob = await WaitForJobAsync(router, createJobId);
        Assert.Equal("SUCCESS", createJob.State);

        TestGit.Run(fixture.CloneB, "remote", "set-url", "--push", "origin",
            Path.Combine(fixture.Root, "missing-push.git"));
        var failedBatch = await CallAsync(router, "runBatch", new
        {
            kind = "PUSH",
            componentIds = new[] { componentId },
            repoTypes = new[] { "IMPL" },
            args = new { confirm = true }
        });
        Assert.True(failedBatch.Ok, failedBatch.Error?.Message);
        var failedJobId = Assert.IsType<RunBatchResultDto>(failedBatch.Data).JobId;
        var failedJob = await WaitForJobAsync(router, failedJobId);
        Assert.True(failedJob.State == "FAILED",
            $"Expected FAILED, actual {failedJob.State}: "
            + string.Join("; ", failedJob.Items.Select(item => $"{item.State}:{item.ErrorCode}:{item.Message}")));

        var stopped = await CallAsync(router, "unbindComponent", new { componentId, mode = "STOP_MANAGE" });
        Assert.True(stopped.Ok, stopped.Error?.Message);
        var jobsBefore = Assert.IsType<JobsDto>((await CallAsync(router, "getJobs", new { limit = 20 })).Data).Total;

        AssertStopped(await CallAsync(router, "runRepoAction", new
        {
            componentId,
            repoType = "IMPL",
            action = "PULL"
        }));
        AssertStopped(await CallAsync(router, "runBatch", new
        {
            kind = "FETCH",
            componentIds = new[] { componentId },
            repoTypes = new[] { "IMPL" }
        }));
        AssertStopped(await CallAsync(router, "beginPullReview", new
        {
            componentIds = new[] { componentId },
            repoTypes = new[] { "IMPL" }
        }));
        AssertStopped(await CallAsync(router, "executePullReview", new { reviewId }));
        AssertStopped(await CallAsync(router, "retryFailed", new { jobId = failedJobId }));
        AssertStopped(await CallAsync(router, "undoCreate", new { jobId = createJobId }));
        AssertStopped(await CallAsync(router, "restoreBackupRef", new
        {
            componentId,
            repoType = "IMPL",
            @ref = "refs/backup/sync/test/IMPL",
            confirm = true
        }));

        var jobsAfter = Assert.IsType<JobsDto>((await CallAsync(router, "getJobs", new { limit = 20 })).Data).Total;
        Assert.Equal(jobsBefore, jobsAfter);
    }

    [Fact]
    public async Task Dispatch_SnapshotPages_ReturnCompleteStableSnapshot()
    {
        using var router = CreateMockRouter();
        var first = await CallAsync(router, "getSnapshotPage", new { limit = 1 });
        Assert.True(first.Ok, first.Error?.Message);
        var page = JsonSerializer.SerializeToElement(first.Data, WebJson);
        var token = page.GetProperty("snapshotId").GetString();
        var total = page.GetProperty("total").GetInt32();
        Assert.True(total > 1);
        var delivered = typeof(HostCommandRouter).GetField("_deliveredIndex", BindingFlags.Instance | BindingFlags.NonPublic)!;
        Assert.Null(delivered.GetValue(router));
        var incomplete = await CallAsync(router, "completeSnapshotPages", new { snapshotId = token });
        Assert.Equal(BridgeErrorCodes.ConcurrentChange, incomplete.Error!.Code);
        var items = new System.Collections.Generic.List<string>();
        while (true)
        {
            foreach (var component in page.GetProperty("snapshot").GetProperty("components").EnumerateArray())
                items.Add(component.GetProperty("componentId").GetString()!);
            var next = page.GetProperty("nextOffset");
            if (next.ValueKind == JsonValueKind.Null) break;
            var result = await CallAsync(router, "getSnapshotPage", new { snapshotId = token, offset = next.GetInt32(), limit = 1 });
            Assert.True(result.Ok, result.Error?.Message);
            page = JsonSerializer.SerializeToElement(result.Data, WebJson);
        }
        Assert.Null(delivered.GetValue(router));
        Assert.True((await CallAsync(router, "completeSnapshotPages", new { snapshotId = token })).Ok);
        Assert.NotNull(delivered.GetValue(router));
        var legacy = await CallAsync(router, "getSnapshot", null);
        Assert.Equal(Assert.IsType<SnapshotDto>(legacy.Data).Components.Select(c => c.ComponentId), items);
        Assert.Equal(total, items.Count);
    }

    [Fact]
    public async Task Dispatch_SnapshotPages_LargeSnapshotFitsBridgeAndPreservesAllData()
    {
        var config = TestAudit.NewConfig();
        using var snapshots = new SnapshotService(config);
        var repo = new RepoDto("IMPL", "SYNCED", null, "main", "abc123", 0, 0, 0, 0, true,
            @"C:\workspace\repo", Array.Empty<string>(), RepoName: "repo");
        var components = Enumerable.Range(0, 1100).Select(i =>
            new ComponentDto($"component-{i}", "SYNCED", 1, new string('x', 2100), null, false,
                Array.Empty<string>(), new[] { repo })).ToArray();
        var snapshot = new SnapshotDto("local", null, null, "2026-01-01", components,
            new CountsDto(components.Length, components.Length, 0));
        Assert.True(JsonSerializer.Serialize(new { id = "test", ok = true, data = snapshot }, WebJson).Length >
            HostCommandRouter.MaxResponseBytes);
        PublishSnapshot(snapshots, snapshot);
        using var router = new HostCommandRouter(config, snapshots);
        var collected = new System.Collections.Generic.List<string>();
        string? token = null;
        var offset = 0;
        var pageCount = 0;
        do
        {
            var result = await CallAsync(router, "getSnapshotPage", new { snapshotId = token, offset, limit = 100 });
            Assert.True(result.Ok, result.Error?.Message);
            Assert.True(JsonSerializer.Serialize(new { id = Guid.NewGuid().ToString(), ok = true, data = result.Data }, WebJson).Length <=
                HostCommandRouter.MaxResponseBytes);
            var page = JsonSerializer.SerializeToElement(result.Data, WebJson);
            token = page.GetProperty("snapshotId").GetString();
            Assert.Equal(components.Length, page.GetProperty("total").GetInt32());
            Assert.Equal(components.Length, page.GetProperty("snapshot").GetProperty("counts").GetProperty("components").GetInt32());
            foreach (var component in page.GetProperty("snapshot").GetProperty("components").EnumerateArray())
            {
                collected.Add(component.GetProperty("componentId").GetString()!);
                Assert.Equal(new string('x', 2100), component.GetProperty("branch").GetString());
                Assert.Equal("abc123", component.GetProperty("repos")[0].GetProperty("headSha").GetString());
            }
            var next = page.GetProperty("nextOffset");
            offset = next.ValueKind == JsonValueKind.Null ? -1 : next.GetInt32();
            pageCount++;
        } while (offset >= 0);
        Assert.True(pageCount > 1);
        Assert.Equal(components.Select(c => c.ComponentId), collected);
        Assert.True((await CallAsync(router, "completeSnapshotPages", new { snapshotId = token })).Ok);
    }

    [Fact]
    public async Task Dispatch_SnapshotPages_InvalidatedSnapshotCannotBeCompleted()
    {
        var config = TestAudit.NewConfig();
        using var snapshots = new SnapshotService(config);
        using var router = new HostCommandRouter(config, snapshots);
        var result = await CallAsync(router, "getSnapshotPage", new { limit = 1 });
        Assert.True(result.Ok);
        var page = JsonSerializer.SerializeToElement(result.Data, WebJson);
        var token = page.GetProperty("snapshotId").GetString();
        snapshots.Invalidate();
        var next = await CallAsync(router, "getSnapshotPage", new { snapshotId = token, offset = 1 });
        Assert.Equal(BridgeErrorCodes.ConcurrentChange, next.Error!.Code);
        var complete = await CallAsync(router, "completeSnapshotPages", new { snapshotId = token });
        Assert.Equal(BridgeErrorCodes.ConcurrentChange, complete.Error!.Code);
    }

    [Fact]
    public async Task Dispatch_SnapshotPages_ConcurrentStartInvalidatesPriorTransfer()
    {
        using var router = CreateMockRouter();
        var first = await CallAsync(router, "getSnapshotPage", new { limit = 1 });
        var id = JsonSerializer.SerializeToElement(first.Data, WebJson).GetProperty("snapshotId").GetString();
        var second = await CallAsync(router, "getSnapshotPage", new { limit = 1 });
        Assert.True(second.Ok);
        var next = await CallAsync(router, "getSnapshotPage", new { snapshotId = id, offset = 1 });
        Assert.Equal(BridgeErrorCodes.ConcurrentChange, next.Error!.Code);
    }

    [Fact]
    public async Task Dispatch_SnapshotPages_RejectsOversizedIndividualComponent()
    {
        var config = TestAudit.NewConfig();
        using var snapshots = new SnapshotService(config);
        var component = new ComponentDto("large", "SYNCED", 1, new string('x', HostCommandRouter.MaxResponseBytes), null,
            false, Array.Empty<string>(), Array.Empty<RepoDto>());
        var snapshot = new SnapshotDto("local", null, null, "2026-01-01", new[] { component });
        PublishSnapshot(snapshots, snapshot);
        using var router = new HostCommandRouter(config, snapshots);
        var result = await CallAsync(router, "getSnapshotPage", new { });
        Assert.Equal(BridgeErrorCodes.ResponseTooLarge, result.Error!.Code);
    }

    [Fact]
    public async Task Dispatch_SnapshotPages_ShrinksPageWhenRequestedComponentsAreTooLarge()
    {
        var config = TestAudit.NewConfig();
        using var snapshots = new SnapshotService(config);
        var components = Enumerable.Range(0, 100).Select(i =>
            new ComponentDto($"large-{i}", "SYNCED", 1, new string('x', 30000), null, false,
                Array.Empty<string>(), Array.Empty<RepoDto>())).ToArray();
        var snapshot = new SnapshotDto("local", null, null, "2026-01-01", components);
        PublishSnapshot(snapshots, snapshot);
        using var router = new HostCommandRouter(config, snapshots);
        var result = await CallAsync(router, "getSnapshotPage", new { limit = 100 });
        Assert.True(result.Ok, result.Error?.Message);
        var page = JsonSerializer.SerializeToElement(result.Data, WebJson);
        var count = page.GetProperty("snapshot").GetProperty("components").GetArrayLength();
        Assert.InRange(count, 1, 99);
        Assert.Equal(count, page.GetProperty("nextOffset").GetInt32());
        Assert.True(JsonSerializer.Serialize(new { id = "test", ok = true, data = result.Data }, WebJson).Length <
            HostCommandRouter.MaxResponseBytes);
    }

    [Fact]
    public async Task Dispatch_GetHostInfo_ReturnsFeaturesAndLimits()
    {
        using var router = CreateMockRouter();

        var result = await CallAsync(router, "getHostInfo", null);

        Assert.True(result.Ok);
        var info = Assert.IsType<HostInfoDto>(result.Data);
        Assert.True(info.Features.FileTree);
        Assert.True(info.Features.WorkspaceTree);
        Assert.True(info.Features.OpenPath);
        Assert.True(info.Features.RepoActions);
        Assert.Equal(2000, info.Limits.MaxDirectoryEntries);
        Assert.Equal(200, info.Limits.MaxCommitsPerPage);
    }

    [Fact]
    public async Task Dispatch_GetComponentDetail_MockComponent_ReturnsFourReposAndActions()
    {
        using var router = CreateMockRouter();
        await CallAsync(router, "getSnapshot", null);

        var result = await CallAsync(
            router,
            "getComponentDetail",
            new { componentId = "MOCK_CF1001_ChanganSigProcgBascFct" });

        Assert.True(result.Ok);
        var detail = Assert.IsType<ComponentDetailDto>(result.Data);
        Assert.Equal(4, detail.Repos.Count);
        Assert.All(detail.Repos, repo => Assert.Equal(5, repo.Actions.Count));
        Assert.False(detail.Ci.Enabled);
    }

    [Fact]
    public async Task Dispatch_GetComponentDetail_ParamValidation()
    {
        using var router = CreateMockRouter();
        await CallAsync(router, "getSnapshot", null);

        var missing = await CallAsync(router, "getComponentDetail", new { });
        Assert.Equal(BridgeErrorCodes.InvalidArgument, missing.Error!.Code);

        var wrongType = await CallAsync(router, "getComponentDetail", new { componentId = 123 });
        Assert.Equal(BridgeErrorCodes.InvalidArgument, wrongType.Error!.Code);

        var unknown = await CallAsync(router, "getComponentDetail", new { componentId = "NOPE" });
        Assert.Equal(BridgeErrorCodes.NotFound, unknown.Error!.Code);
    }

    [Fact]
    public async Task Dispatch_GetCiStatus_ReturnsMockNoneAggregate()
    {
        using var router = CreateMockRouter();
        await CallAsync(router, "getSnapshot", null);

        var result = await CallAsync(
            router,
            "getCiStatus",
            new { componentId = "MOCK_CF1001_ChanganSigProcgBascFct" });

        Assert.True(result.Ok);
        var status = Assert.IsType<CiStatusDto>(result.Data);
        Assert.False(status.Enabled);
        Assert.Empty(status.Latest);
        Assert.Equal("NONE", status.Aggregate.WorstState);
        Assert.Equal(4, status.Aggregate.ByState["NONE"]);
    }

    [Fact]
    public async Task Dispatch_RunRepoAction_MockLocalPathMissing_ReturnsRepoNotLocal()
    {
        using var router = CreateMockRouter();
        await CallAsync(router, "getSnapshot", null);

        // M2：矩阵允许但 Mock 快照的本地路径不存在 → E_REPO_NOT_LOCAL（不产生写操作）。
        var result = await CallAsync(
            router,
            "runRepoAction",
            new { componentId = "MOCK_CF1001_ChanganSigProcgBascFct", repoType = "DESIGN", action = "PULL" });

        Assert.False(result.Ok);
        Assert.Equal(BridgeErrorCodes.RepoNotLocal, result.Error!.Code);

        var badAction = await CallAsync(
            router,
            "runRepoAction",
            new { componentId = "MOCK_CF1001_ChanganSigProcgBascFct", repoType = "DESIGN", action = "RESET" });
        Assert.Equal(BridgeErrorCodes.InvalidArgument, badAction.Error!.Code);
    }

    [Fact]
    public async Task Dispatch_RunRepoAction_RealRepo_CommitSucceedsAndTokenNotLeaked()
    {
        var token = "ghp_router_fake_token_9876543210";
        using var fixture = GitRemoteFixture.Create();
        var config = TestAudit.NewConfig(fixture.Root, token);
        using var router = new HostCommandRouter(
            config,
            new SnapshotService(config),
            new RecordingLauncher());

        var snapshot = await CallAsync(router, "getSnapshot", null);
        Assert.True(snapshot.Ok);
        Assert.Equal("local", Assert.IsType<SnapshotDto>(snapshot.Data).Source);

        File.WriteAllText(Path.Combine(fixture.CloneB, "router-commit.txt"), "x");
        TestGit.Run(fixture.CloneB, "add", "router-commit.txt");
        var result = await CallAsync(
            router,
            "runRepoAction",
            new
            {
                componentId = "CF100A_Demo",
                repoType = "IMPL",
                action = "COMMIT",
                args = new { message = "router e2e commit", confirm = true }
            });

        Assert.True(result.Ok);
        Assert.Equal("router e2e commit", TestGit.Capture(fixture.CloneB, "log", "-1", "--pretty=%s"));
        var json = JsonSerializer.Serialize(result, WebJson);
        Assert.Contains("\"accepted\":true", json, StringComparison.Ordinal);
        Assert.DoesNotContain(token, json, StringComparison.Ordinal);
        Assert.DoesNotContain(
            Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(token + ":")),
            json,
            StringComparison.Ordinal);
    }

    [Fact]
    public async Task Dispatch_WithoutWorkspace_TreeAndOpenReturnWorkspaceUnset()
    {
        using var router = CreateMockRouter();
        await CallAsync(router, "getSnapshot", null);

        foreach (var method in new[] { "getRepoTree", "getWorkspaceTree", "openPath" })
        {
            var result = await CallAsync(
                router,
                method,
                method == "openPath" ? new { path = "a.txt" } : new { });
            Assert.False(result.Ok);
            Assert.Equal(BridgeErrorCodes.WorkspaceUnset, result.Error!.Code);
        }
    }

    [Fact]
    public async Task Dispatch_CancelledToken_ReturnsTimeoutCode()
    {
        using var router = CreateMockRouter();
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();

        var result = await router.DispatchAsync("getSnapshot", null, cancelled.Token);

        Assert.False(result.Ok);
        Assert.Equal(BridgeErrorCodes.Timeout, result.Error!.Code);
    }

    [Fact]
    public async Task Dispatch_SerializedData_IsCamelCase()
    {
        using var router = CreateMockRouter();
        await CallAsync(router, "getSnapshot", null);
        var result = await CallAsync(
            router,
            "getComponentDetail",
            new { componentId = "MOCK_CF1001_ChanganSigProcgBascFct" });

        var json = JsonSerializer.Serialize(result.Data, WebJson);

        Assert.Contains("\"componentId\"", json, StringComparison.Ordinal);
        Assert.Contains("\"aggregateState\"", json, StringComparison.Ordinal);
        Assert.Contains("\"repos\"", json, StringComparison.Ordinal);
        Assert.DoesNotContain("\"ComponentId\"", json, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Dispatch_WithWorkspace_EndToEnd_TreeDetailAndOpen()
    {
        using var ws = new TempWorkspace();
        var impl = ws.Dir("CF100A_Demo_Impl");
        TestGit.InitRepo(impl);
        TestGit.Run(impl, "remote", "add", "origin", "https://example.test/team/CF100A_Demo_Impl.git");
        ws.CreateFile("CF100A_Demo_Impl/README.md", "readme");
        ws.Dir("misc");

        var launcher = new RecordingLauncher();
        using var router = CreateWorkspaceRouter(ws.Root, launcher);

        var snapshot = await CallAsync(router, "getSnapshot", null);
        Assert.True(snapshot.Ok);
        Assert.Equal("local", Assert.IsType<SnapshotDto>(snapshot.Data).Source);

        var workspaceTree = await CallAsync(router, "getWorkspaceTree", new { path = string.Empty });
        Assert.True(workspaceTree.Ok);
        var wsTree = Assert.IsType<WorkspaceTreeDto>(workspaceTree.Data);
        Assert.Contains(wsTree.Entries, entry => entry.Kind == "COMPONENT");
        Assert.Contains(wsTree.Entries, entry => entry.Kind == "UNBOUND_GROUP");

        var repoTree = await CallAsync(
            router,
            "getRepoTree",
            new { componentId = "CF100A_Demo", repoType = "IMPL", path = string.Empty });
        Assert.True(repoTree.Ok);
        var tree = Assert.IsType<RepoTreeDto>(repoTree.Data);
        Assert.Equal(impl, tree.RootPath);
        Assert.Contains(tree.Entries, entry => entry.Name == "README.md");

        var detail = await CallAsync(
            router,
            "getRepoDetail",
            new { componentId = "CF100A_Demo", repoType = "IMPL" });
        Assert.True(detail.Ok);
        Assert.Empty(Assert.IsType<RepoDetailResponse>(detail.Data).Commits.Items);

        var commits = await CallAsync(
            router,
            "getCommits",
            new { componentId = "CF100A_Demo", repoType = "IMPL", skip = 0, take = 5 });
        Assert.True(commits.Ok);
        Assert.Empty(Assert.IsType<CommitsPageDto>(commits.Data).Items);

        var opened = await CallAsync(
            router,
            "openPath",
            new
            {
                componentId = "CF100A_Demo",
                repoType = "IMPL",
                path = "README.md",
                mode = "open"
            });
        Assert.True(opened.Ok);
        Assert.Single(launcher.Calls);
    }

    [Fact]
    public async Task Dispatch_WithWorkspace_ParamValidation()
    {
        using var ws = new TempWorkspace();
        ws.Dir("CF100A_Demo_Impl");
        using var router = CreateWorkspaceRouter(ws.Root, new RecordingLauncher());
        await CallAsync(router, "getSnapshot", null);

        var missingRepoType = await CallAsync(
            router,
            "getRepoDetail",
            new { componentId = "CF100A_Demo" });
        Assert.Equal(BridgeErrorCodes.InvalidArgument, missingRepoType.Error!.Code);

        var badRepoType = await CallAsync(
            router,
            "getCommits",
            new { componentId = "CF100A_Demo", repoType = "MAIN", skip = 0, take = 5 });
        Assert.Equal(BridgeErrorCodes.InvalidArgument, badRepoType.Error!.Code);

        var badComponent = await CallAsync(
            router,
            "getRepoTree",
            new { repoType = "IMPL" });
        Assert.Equal(BridgeErrorCodes.InvalidArgument, badComponent.Error!.Code);

        var badParams = await CallAsync(router, "getRepoTree", "not-an-object");
        Assert.Equal(BridgeErrorCodes.InvalidArgument, badParams.Error!.Code);
    }

    private static void PublishSnapshot(SnapshotService snapshots, SnapshotDto snapshot) =>
        typeof(SnapshotService).GetMethod("PublishUnsafe", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(snapshots, new object[] { snapshot });

    private static HostCommandRouter CreateMockRouter()
    {
        // 审计-lite 落点隔离到临时目录，避免单测写真实 %LOCALAPPDATA%。
        var config = TestAudit.NewConfig();
        return new HostCommandRouter(config, new SnapshotService(config));
    }

    private static HostCommandRouter CreateWorkspaceRouter(string workspaceRoot, RecordingLauncher launcher)
    {
        var config = TestAudit.NewConfig(workspaceRoot);
        return new HostCommandRouter(config, new SnapshotService(config), launcher);
    }

    private static async Task<CommandResult> CallAsync(
        HostCommandRouter router,
        string method,
        object? parameters)
    {
        JsonElement? element = parameters is null
            ? null
            : JsonSerializer.SerializeToElement(parameters, WebJson);
        return await router.DispatchAsync(method, element, CancellationToken.None);
    }

    private static async Task<JobDto> WaitForJobAsync(HostCommandRouter router, string jobId)
    {
        JobDto? lastJob = null;
        for (var attempt = 0; attempt < 2400; attempt++)
        {
            var result = await CallAsync(router, "getJob", new { jobId });
            Assert.True(result.Ok, result.Error?.Message);
            lastJob = Assert.IsType<JobDto>(result.Data);
            if (lastJob.State is "SUCCESS" or "PARTIAL" or "FAILED" or "CANCELED" or "INTERRUPTED")
                return lastJob;
            await Task.Delay(25);
        }

        throw new TimeoutException(
            $"Job {jobId} did not reach a terminal state; last state={lastJob?.State}, message={lastJob?.Message}");
    }

    private static void AssertStopped(CommandResult result)
    {
        Assert.False(result.Ok);
        Assert.Equal(BridgeErrorCodes.ActionNotAllowed, result.Error!.Code);
        Assert.Contains("停止管理", result.Error.Message, StringComparison.Ordinal);
    }
}
