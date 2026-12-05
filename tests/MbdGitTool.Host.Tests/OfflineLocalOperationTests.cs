using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using MbdGitTool.Core.Contracts;
using MbdGitTool.Core.Domain;
using MbdGitTool.Host.Bridge;
using MbdGitTool.Host.Services;

namespace MbdGitTool.Host.Tests;

public sealed class OfflineLocalOperationTests
{
    [Fact]
    public async Task AvailableRemote_CommitFetchesBeforeLocalWrite()
    {
        using var fixture = GitRemoteFixture.Create();
        fixture.CommitAndPushFromA("remote ahead");
        var remoteHead = GitRemoteFixture.BareHead(fixture.BarePath);
        File.WriteAllText(Path.Combine(fixture.CloneB, "staged.txt"), "local change");
        TestGit.Run(fixture.CloneB, "add", "staged.txt");
        var result = await new RepoActionService().RunAsync(Commit(), Index(fixture, offline: false));

        Assert.True(result.Ok, JsonSerializer.Serialize(result));
        Assert.Equal(remoteHead, TestGit.Capture(fixture.CloneB, "rev-parse", "refs/remotes/origin/main"));
    }

    [Fact]
    public async Task UnknownRelationship_FailedFetch_DoesNotBlockSafeCommitAndWarns()
    {
        using var fixture = GitRemoteFixture.Create();
        TestGit.Run(fixture.CloneB, "remote", "set-url", "origin",
            Path.Combine(fixture.Root, "unreachable", Path.GetFileName(fixture.BarePath)));
        File.WriteAllText(Path.Combine(fixture.CloneB, "staged.txt"), "local change");
        TestGit.Run(fixture.CloneB, "add", "staged.txt");
        var oldHead = GitRemoteFixture.Head(fixture.CloneB);
        var result = await new RepoActionService().RunAsync(Commit(), Index(fixture, offline: false));

        Assert.True(result.Ok, JsonSerializer.Serialize(result));
        Assert.NotEqual(oldHead, GitRemoteFixture.Head(fixture.CloneB));
        Assert.Contains("fetch", JsonSerializer.Serialize(result.Data), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task ExplicitOffline_SkipsFetchButAllowsSafeCommit()
    {
        using var fixture = GitRemoteFixture.Create();
        File.WriteAllText(Path.Combine(fixture.CloneB, "staged.txt"), "local change");
        TestGit.Run(fixture.CloneB, "add", "staged.txt");
        var git = new TrackingGitCli();
        var result = await new RepoActionService(git).RunAsync(Commit(), Index(fixture, offline: true));

        Assert.True(result.Ok, JsonSerializer.Serialize(result));
        Assert.Equal(0, git.FetchCount);
        Assert.Contains("离线", JsonSerializer.Serialize(result.Data, new JsonSerializerOptions
        {
            Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
        }), StringComparison.Ordinal);
    }

    [Fact]
    public async Task CachedRemoteSnapshotWithError_SkipsFetchButAllowsSafeCommit()
    {
        using var fixture = GitRemoteFixture.Create();
        File.WriteAllText(Path.Combine(fixture.CloneB, "staged.txt"), "local change");
        TestGit.Run(fixture.CloneB, "add", "staged.txt");
        var snapshot = TestData.Snapshot(fixture.Root, new ComponentSpec("CF100A_Demo", new[]
        {
            new RepoSpec("IMPL", fixture.CloneB, State: "UNKNOWN", HeadSha: GitRemoteFixture.Head(fixture.CloneB))
        })) with { Source = "local+gitea", Error = "远程离线" };
        var git = new TrackingGitCli();
        var result = await new RepoActionService(git).RunAsync(Commit(), SnapshotIndex.Build(snapshot));

        Assert.True(result.Ok, JsonSerializer.Serialize(result));
        Assert.Equal(0, git.FetchCount);
    }

    [Theory]
    [InlineData("AHEAD")]
    [InlineData("BEHIND")]
    [InlineData("DIVERGED")]
    public async Task OfflineRelationshipState_ExposesAndAllowsLocalCommit(string state)
    {
        using var fixture = GitRemoteFixture.Create();
        File.WriteAllText(Path.Combine(fixture.CloneB, "staged.txt"), "local change");
        TestGit.Run(fixture.CloneB, "add", "staged.txt");
        var oldHead = GitRemoteFixture.Head(fixture.CloneB);
        var snapshot = TestData.Snapshot(fixture.Root, new ComponentSpec("CF100A_Demo", new[]
        {
            new RepoSpec("IMPL", fixture.CloneB, State: state, HeadSha: oldHead)
        })) with { Error = "远程离线" };
        var index = SnapshotIndex.Build(snapshot);
        var service = new RepoActionService();
        var detail = Assert.IsType<ComponentDetailDto>(
            new ComponentDetailService(() => index, service).Get(new GetComponentDetailParams("CF100A_Demo")).Data);
        Assert.True(Assert.Single(Assert.Single(detail.Repos).Actions, action => action.Action == "COMMIT").Enabled);

        var result = await service.RunAsync(Commit(), index);

        Assert.True(result.Ok, JsonSerializer.Serialize(result));
        Assert.NotEqual(oldHead, GitRemoteFixture.Head(fixture.CloneB));
    }

    [Fact]
    public async Task UnknownDetachedHead_DoesNotCreateDetachedCommit()
    {
        using var fixture = GitRemoteFixture.Create();
        TestGit.Run(fixture.CloneB, "checkout", "-q", "--detach", "HEAD");
        File.WriteAllText(Path.Combine(fixture.CloneB, "staged.txt"), "local change");
        TestGit.Run(fixture.CloneB, "add", "staged.txt");
        var head = GitRemoteFixture.Head(fixture.CloneB);
        var snapshot = TestData.Snapshot(fixture.Root, new ComponentSpec("CF100A_Demo", new[]
        {
            new RepoSpec("IMPL", fixture.CloneB, State: "UNKNOWN", Branch: null, HeadSha: head)
        })) with { Error = "远程离线" };
        var index = SnapshotIndex.Build(snapshot);
        var service = new RepoActionService();
        var detail = Assert.IsType<ComponentDetailDto>(
            new ComponentDetailService(() => index, service).Get(new GetComponentDetailParams("CF100A_Demo")).Data);
        var availability = Assert.Single(Assert.Single(detail.Repos).Actions, action => action.Action == "COMMIT");
        Assert.False(availability.Enabled);
        Assert.Contains("detached", availability.Reason, StringComparison.OrdinalIgnoreCase);
        var result = await service.RunAsync(Commit(), index);

        Assert.False(result.Ok, JsonSerializer.Serialize(result));
        Assert.Equal(BridgeErrorCodes.ActionNotAllowed, result.Error!.Code);
        Assert.Equal(head, GitRemoteFixture.Head(fixture.CloneB));
        var staleBranchResult = await service.RunAsync(Commit(), Index(fixture, offline: true));
        Assert.False(staleBranchResult.Ok, JsonSerializer.Serialize(staleBranchResult));
        Assert.Equal(BridgeErrorCodes.ActionNotAllowed, staleBranchResult.Error!.Code);
        Assert.Equal(head, GitRemoteFixture.Head(fixture.CloneB));
    }

    [Fact]
    public async Task Commit_WhenIndexChangesDuringFetch_DoesNotCommitAdditionalContent()
    {
        using var fixture = GitRemoteFixture.Create();
        File.WriteAllText(Path.Combine(fixture.CloneB, "confirmed.txt"), "confirmed");
        TestGit.Run(fixture.CloneB, "add", "confirmed.txt");
        File.WriteAllText(Path.Combine(fixture.CloneB, "later.txt"), "later");
        var head = GitRemoteFixture.Head(fixture.CloneB);
        var git = new MutateDuringFetchGitCli(path => TestGit.Run(path, "add", "later.txt"));
        var result = await new RepoActionService(git).RunAsync(Commit(), Index(fixture, offline: false));

        Assert.False(result.Ok, JsonSerializer.Serialize(result));
        Assert.Equal(BridgeErrorCodes.ConcurrentChange, result.Error!.Code);
        Assert.Equal(head, GitRemoteFixture.Head(fixture.CloneB));
        Assert.Contains("later.txt", TestGit.Capture(fixture.CloneB, "diff", "--cached", "--name-only"));
    }

    [Fact]
    public async Task ExplicitOffline_AllowsCheckoutOfExistingLocalBranch()
    {
        using var fixture = GitRemoteFixture.Create();
        TestGit.Run(fixture.CloneB, "branch", "feature");
        var git = new TrackingGitCli();
        var args = JsonSerializer.SerializeToElement(new { confirm = true, branch = "feature" })
            .EnumerateObject().ToDictionary(pair => pair.Name, pair => pair.Value, StringComparer.Ordinal);
        var result = await new RepoActionService(git).RunAsync(
            new RunRepoActionParams("CF100A_Demo", "IMPL", "CHKOUT", args),
            Index(fixture, offline: true));

        Assert.True(result.Ok, JsonSerializer.Serialize(result));
        Assert.Equal("feature", GitRemoteFixture.Branch(fixture.CloneB));
        Assert.Equal(0, git.FetchCount);
    }

    [Fact]
    public async Task LocalCommit_JournalIsStartedBeforeFetchAndClosedAfterSuccess()
    {
        using var fixture = GitRemoteFixture.Create();
        File.WriteAllText(Path.Combine(fixture.CloneB, "staged.txt"), "local change");
        TestGit.Run(fixture.CloneB, "add", "staged.txt");
        var config = TestAudit.NewConfig(fixture.Root);
        var journal = new OperationJournal(config);
        var git = new JournalObservingGitCli(journal);
        var result = await new RepoActionService(git, journal: journal)
            .RunAsync(Commit(), Index(fixture, offline: false));

        Assert.True(result.Ok, JsonSerializer.Serialize(result));
        Assert.True(git.SawStartedBeforeFetch);
        var records = journal.ReadAll();
        Assert.Equal(2, records.Count);
        Assert.Equal(OperationJournal.StatusStarted, records[0].Status);
        Assert.Equal(OperationJournal.StatusDone, records[1].Status);
    }

    [Fact]
    public async Task BatchCommit_FailedFetchIsIncludedInPerRepositoryResult()
    {
        using var fixture = GitRemoteFixture.Create();
        TestGit.Run(fixture.CloneB, "remote", "set-url", "origin",
            Path.Combine(fixture.Root, "unreachable", Path.GetFileName(fixture.BarePath)));
        File.WriteAllText(Path.Combine(fixture.CloneB, "staged.txt"), "local change");
        TestGit.Run(fixture.CloneB, "add", "staged.txt");
        var config = TestAudit.NewConfig(fixture.Root);
        using var snapshots = new SnapshotService(config);
        using var router = new HostCommandRouter(config, snapshots, new RecordingLauncher());
        var request = JsonSerializer.SerializeToElement(new
        {
            kind = "COMMIT",
            componentIds = new[] { "CF100A_Demo" },
            repoTypes = new[] { "IMPL" },
            args = new { confirm = true, message = "batch local commit" }
        });
        var submitted = await router.DispatchAsync("runBatch", request, CancellationToken.None);
        Assert.True(submitted.Ok, JsonSerializer.Serialize(submitted));
        var jobId = Assert.IsType<RunBatchResultDto>(submitted.Data).JobId;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        JobDto job;
        do
        {
            var parameters = JsonSerializer.SerializeToElement(new { jobId });
            var result = await router.DispatchAsync("getJob", parameters, timeout.Token);
            Assert.True(result.Ok, JsonSerializer.Serialize(result));
            job = Assert.IsType<JobDto>(result.Data);
            if (job.State is "PENDING" or "RUNNING") await Task.Delay(50, timeout.Token);
        } while (job.State is "PENDING" or "RUNNING");

        var item = Assert.Single(job.Items);
        Assert.True(item.State == "OK", JsonSerializer.Serialize(item));
        Assert.Contains("fetch", item.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task BatchCreate_WithAvailableRemote_FetchesBeforeCreatingLocalBranch()
    {
        using var fixture = GitRemoteFixture.Create();
        var localHead = GitRemoteFixture.Head(fixture.CloneB);
        fixture.CommitAndPushFromA("remote ahead");
        var remoteHead = GitRemoteFixture.BareHead(fixture.BarePath);
        var item = await RunLocalBatchAsync(fixture, "CREATE", new { confirm = true, branch = "feature/batch" });

        Assert.Equal("OK", item.State);
        Assert.Equal(localHead, TestGit.Capture(fixture.CloneB, "rev-parse", "refs/heads/feature/batch"));
        Assert.Equal(remoteHead, TestGit.Capture(fixture.CloneB, "rev-parse", "refs/remotes/origin/main"));
    }

    [Fact]
    public async Task BatchCreate_WithFailedFetch_StillCreatesBranchAndReportsWarning()
    {
        using var fixture = GitRemoteFixture.Create();
        TestGit.Run(fixture.CloneB, "remote", "set-url", "origin",
            Path.Combine(fixture.Root, "unreachable", Path.GetFileName(fixture.BarePath)));
        var localHead = GitRemoteFixture.Head(fixture.CloneB);
        var item = await RunLocalBatchAsync(fixture, "CREATE", new { confirm = true, branch = "feature/batch" });

        Assert.Equal("OK", item.State);
        Assert.Equal(localHead, TestGit.Capture(fixture.CloneB, "rev-parse", "refs/heads/feature/batch"));
        Assert.Contains("fetch", item.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task BatchCreate_Offline_SkipsFetchAndReportsWarning()
    {
        using var fixture = GitRemoteFixture.Create();
        var trackedHead = TestGit.Capture(fixture.CloneB, "rev-parse", "refs/remotes/origin/main");
        fixture.CommitAndPushFromA("remote ahead");
        var config = TestAudit.NewConfig(fixture.Root) with { GiteaBaseUrl = "not-a-url", GiteaOrg = "test" };
        var item = await RunLocalBatchAsync(fixture, "CREATE",
            new { confirm = true, branch = "feature/batch" }, config);

        Assert.True(item.State == "OK", JsonSerializer.Serialize(item));
        Assert.Equal(trackedHead, TestGit.Capture(fixture.CloneB, "rev-parse", "refs/remotes/origin/main"));
        Assert.Contains("离线", item.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task FixDetached_WithAvailableRemote_FetchesBeforeCreatingLocalBranch()
    {
        using var fixture = GitRemoteFixture.Create();
        TestGit.Run(fixture.CloneB, "checkout", "-q", "--detach", "HEAD");
        var localHead = GitRemoteFixture.Head(fixture.CloneB);
        fixture.CommitAndPushFromA("remote ahead");
        var remoteHead = GitRemoteFixture.BareHead(fixture.BarePath);
        var item = await RunLocalBatchAsync(fixture, "FIX_DETACHED",
            new { confirm = true, branch = "feature/detached" });

        Assert.Equal("OK", item.State);
        Assert.Equal(localHead, TestGit.Capture(fixture.CloneB, "rev-parse", "refs/heads/feature/detached"));
        Assert.Equal(remoteHead, TestGit.Capture(fixture.CloneB, "rev-parse", "refs/remotes/origin/main"));
    }

    [Fact]
    public async Task ClearUpstream_WithFailedFetch_StillClearsAndReportsWarning()
    {
        using var fixture = GitRemoteFixture.Create();
        TestGit.Run(fixture.CloneB, "remote", "set-url", "origin",
            Path.Combine(fixture.Root, "unreachable", Path.GetFileName(fixture.BarePath)));
        var item = await RunLocalBatchAsync(fixture, "FIX_UPSTREAM",
            new { confirm = true, mode = "CLEAR_UPSTREAM" });

        Assert.Equal("OK", item.State);
        Assert.Equal(string.Empty, TestGit.Capture(fixture.CloneB, "for-each-ref",
            "--format=%(upstream:short)", "refs/heads/main"));
        Assert.Contains("fetch", item.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task BatchCreate_WhenHeadOrBranchMovesDuringFetch_RefusesToCreateBranch(bool changeBranch)
    {
        using var fixture = GitRemoteFixture.Create();
        var git = new MutateDuringFetchGitCli(path =>
        {
            if (changeBranch)
                TestGit.Run(path, "switch", "-q", "-c", "external-branch");
            else
                TestGit.Run(path, "commit", "-q", "--allow-empty", "-m", "external change");
        });
        var item = await RunLocalBatchWithGitAsync(fixture, "CREATE",
            new { confirm = true, branch = "feature/race" }, git);

        Assert.Equal("FAILED", item.State);
        Assert.Equal(BridgeErrorCodes.ConcurrentChange, item.ErrorCode);
        Assert.Equal(string.Empty, TestGit.Capture(fixture.CloneB, "branch", "--list", "feature/race"));
    }

    [Fact]
    public async Task ClearUpstream_WhenConfigurationChangesDuringFetch_DoesNotClearNewValue()
    {
        using var fixture = GitRemoteFixture.Create();
        var git = new MutateDuringFetchGitCli(path =>
            TestGit.Run(path, "config", "branch.main.merge", "refs/heads/changed"));
        var item = await RunLocalBatchWithGitAsync(fixture, "FIX_UPSTREAM",
            new { confirm = true, mode = "CLEAR_UPSTREAM" }, git);

        Assert.Equal("FAILED", item.State);
        Assert.Equal(BridgeErrorCodes.ConcurrentChange, item.ErrorCode);
        Assert.Equal("refs/heads/changed", TestGit.Capture(fixture.CloneB, "config", "--get", "branch.main.merge"));
    }

    private static async Task<JobItemDto> RunLocalBatchWithGitAsync(
        GitRemoteFixture fixture, string kind, object arguments, GitCli git)
    {
        var config = TestAudit.NewConfig(fixture.Root);
        var journal = new OperationJournal(config);
        var actions = new RepoActionService(git, config: config, journal: journal);
        using var snapshots = new SnapshotService(config);
        using var engine = new JobEngine(config, snapshots, git, actions: actions, journal: journal);
        var args = JsonSerializer.SerializeToElement(arguments)
            .EnumerateObject().ToDictionary(pair => pair.Name, pair => pair.Value, StringComparer.Ordinal);
        var submitted = engine.RunBatch(new RunBatchParams(kind,
            new[] { "CF100A_Demo" }, new[] { "IMPL" }, args));
        Assert.True(submitted.Ok, JsonSerializer.Serialize(submitted));
        var jobId = Assert.IsType<RunBatchResultDto>(submitted.Data).JobId;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        JobDto job;
        do
        {
            var result = engine.GetJob(new GetJobParams(jobId));
            Assert.True(result.Ok, JsonSerializer.Serialize(result));
            job = Assert.IsType<JobDto>(result.Data);
            if (job.State is "PENDING" or "RUNNING") await Task.Delay(50, timeout.Token);
        } while (job.State is "PENDING" or "RUNNING");

        return Assert.Single(job.Items);
    }

    private static async Task<JobItemDto> RunLocalBatchAsync(
        GitRemoteFixture fixture, string kind, object arguments, AppConfig? config = null)
    {
        var effectiveConfig = config ?? TestAudit.NewConfig(fixture.Root);
        using var snapshots = new SnapshotService(effectiveConfig);
        using var router = new HostCommandRouter(effectiveConfig, snapshots, new RecordingLauncher());
        var request = JsonSerializer.SerializeToElement(new
        {
            kind,
            componentIds = new[] { "CF100A_Demo" },
            repoTypes = new[] { "IMPL" },
            args = arguments
        });
        var submitted = await router.DispatchAsync("runBatch", request, CancellationToken.None);
        Assert.True(submitted.Ok, JsonSerializer.Serialize(submitted));
        var jobId = Assert.IsType<RunBatchResultDto>(submitted.Data).JobId;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        JobDto job;
        do
        {
            var result = await router.DispatchAsync("getJob", JsonSerializer.SerializeToElement(new { jobId }), timeout.Token);
            Assert.True(result.Ok, JsonSerializer.Serialize(result));
            job = Assert.IsType<JobDto>(result.Data);
            if (job.State is "PENDING" or "RUNNING") await Task.Delay(50, timeout.Token);
        } while (job.State is "PENDING" or "RUNNING");
        return Assert.Single(job.Items);
    }

    [Fact]
    public async Task UnknownRelationship_WithInProgressMerge_DoesNotCommit()
    {
        using var fixture = GitRemoteFixture.Create();
        File.WriteAllText(Path.Combine(fixture.CloneB, "staged.txt"), "local change");
        TestGit.Run(fixture.CloneB, "add", "staged.txt");
        var head = GitRemoteFixture.Head(fixture.CloneB);
        File.WriteAllText(Path.Combine(fixture.CloneB, ".git", "MERGE_HEAD"), head + "\n");
        var result = await new RepoActionService().RunAsync(Commit(), Index(fixture, offline: true));

        Assert.False(result.Ok);
        Assert.Equal(head, GitRemoteFixture.Head(fixture.CloneB));
        Assert.True(File.Exists(Path.Combine(fixture.CloneB, ".git", "MERGE_HEAD")));
    }

    private static RunRepoActionParams Commit()
    {
        var args = JsonSerializer.SerializeToElement(new { confirm = true, message = "local commit" })
            .EnumerateObject().ToDictionary(pair => pair.Name, pair => pair.Value, StringComparer.Ordinal);
        return new RunRepoActionParams("CF100A_Demo", "IMPL", "COMMIT", args);
    }

    private static SnapshotIndex Index(GitRemoteFixture fixture, bool offline)
    {
        var snapshot = TestData.Snapshot(fixture.Root, new ComponentSpec("CF100A_Demo", new[]
        {
            new RepoSpec("IMPL", fixture.CloneB, State: "UNKNOWN", HeadSha: GitRemoteFixture.Head(fixture.CloneB))
        }));
        return SnapshotIndex.Build(offline ? snapshot with { Error = "远程离线" } : snapshot);
    }

    private sealed class TrackingGitCli : GitCli
    {
        public int FetchCount { get; private set; }

        public override Task<GitResult> RunAsync(string workingDirectory, IReadOnlyList<string> arguments,
            CancellationToken cancellationToken = default, TimeSpan? timeout = null,
            IReadOnlyDictionary<string, string>? extraEnvironment = null)
        {
            if (arguments.Contains("fetch")) FetchCount++;
            return base.RunAsync(workingDirectory, arguments, cancellationToken, timeout, extraEnvironment);
        }
    }

    private sealed class MutateDuringFetchGitCli(Action<string> mutate) : GitCli
    {
        public override async Task<GitResult> RunAsync(string workingDirectory, IReadOnlyList<string> arguments,
            CancellationToken cancellationToken = default, TimeSpan? timeout = null,
            IReadOnlyDictionary<string, string>? extraEnvironment = null)
        {
            var result = await base.RunAsync(workingDirectory, arguments, cancellationToken, timeout, extraEnvironment);
            if (arguments.Contains("fetch") && result.Success)
                mutate(workingDirectory);
            return result;
        }
    }

    private sealed class JournalObservingGitCli(OperationJournal journal) : GitCli
    {
        public bool SawStartedBeforeFetch { get; private set; }

        public override Task<GitResult> RunAsync(string workingDirectory, IReadOnlyList<string> arguments,
            CancellationToken cancellationToken = default, TimeSpan? timeout = null,
            IReadOnlyDictionary<string, string>? extraEnvironment = null)
        {
            if (arguments.Contains("fetch"))
                SawStartedBeforeFetch = journal.ReadUnresolved().Any(entry => entry.Action == "COMMIT");
            return base.RunAsync(workingDirectory, arguments, cancellationToken, timeout, extraEnvironment);
        }
    }
}
