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

public sealed class PullReviewTests
{
    private static readonly JsonSerializerOptions WebJson = new(JsonSerializerDefaults.Web);

    [Fact]
    public async Task DivergedPull_RequiresChoice_ThenMergesOnlyOnce()
    {
        using var fixture = GitRemoteFixture.Create();
        File.WriteAllText(Path.Combine(fixture.CloneB, "local.txt"), "local");
        TestGit.CommitAll(fixture.CloneB, "local change");
        var localHead = GitRemoteFixture.Head(fixture.CloneB);
        fixture.CommitAndPushFromA("remote change");
        var remoteHead = GitRemoteFixture.BareHead(fixture.BarePath);
        var config = TestAudit.NewConfig(fixture.Root);
        using var snapshots = new SnapshotService(config);
        using var router = new HostCommandRouter(config, snapshots, new RecordingLauncher());
        Assert.True((await Call(router, "getSnapshot", null)).Ok);

        var started = await Call(router, "beginPullReview", new
        {
            componentIds = new[] { "CF100A_Demo" },
            repoTypes = new[] { "IMPL" }
        });
        Assert.True(started.Ok, Describe(started));
        var reviewId = Json(started).GetProperty("reviewId").GetString()!;
        var page = await WaitReview(router, reviewId);
        Assert.Equal("READY", page.GetProperty("status").GetString());
        var row = Assert.Single(page.GetProperty("items").EnumerateArray());
        Assert.Equal("DIVERGED", row.GetProperty("state").GetString());
        Assert.Equal(localHead, row.GetProperty("localHead").GetString());
        Assert.Equal(remoteHead, row.GetProperty("remoteHead").GetString());
        Assert.Equal(localHead, GitRemoteFixture.Head(fixture.CloneB));
        Assert.False(File.Exists(Path.Combine(fixture.CloneB, "remote_change.txt")));

        var withoutChoice = await Call(router, "executePullReview", new { reviewId });
        Assert.False(withoutChoice.Ok);
        Assert.Equal(localHead, GitRemoteFixture.Head(fixture.CloneB));
        var choices = await Call(router, "setPullReviewChoices", new
        {
            reviewId,
            decisions = new[] { new { componentId = "CF100A_Demo", repoType = "IMPL", strategy = "MERGE" } }
        });
        Assert.True(choices.Ok, Describe(choices));
        var submitted = await Call(router, "executePullReview", new { reviewId });
        Assert.True(submitted.Ok, Describe(submitted));
        var jobId = Json(submitted).GetProperty("jobId").GetString()!;
        var job = await WaitJob(router, jobId);
        Assert.Equal("SUCCESS", job.State);
        Assert.Equal("OK", Assert.Single(job.Items).State);
        Assert.Equal("1", TestGit.Capture(fixture.CloneB, "rev-list", "--count", "--merges", "HEAD"));
        Assert.Equal(localHead, TestGit.Capture(fixture.CloneB, "rev-parse", "HEAD^1"));
        Assert.Equal(remoteHead, TestGit.Capture(fixture.CloneB, "rev-parse", "HEAD^2"));
        Assert.False((await Call(router, "executePullReview", new { reviewId })).Ok);
        var submittedReview = await Call(router, "getPullReview", new { reviewId });
        Assert.False(submittedReview.Ok);
        Assert.Equal(BridgeErrorCodes.ActionNotAllowed, submittedReview.Error?.Code);
    }

    [Fact]
    public async Task StoppingReview_DoesNotChangeBranchOrCreateJob()
    {
        using var fixture = GitRemoteFixture.Create();
        fixture.CommitAndPushFromA("remote change");
        var head = GitRemoteFixture.Head(fixture.CloneB);
        var config = TestAudit.NewConfig(fixture.Root);
        using var snapshots = new SnapshotService(config);
        using var router = new HostCommandRouter(config, snapshots, new RecordingLauncher());
        Assert.True((await Call(router, "getSnapshot", null)).Ok);
        var reviewId = await Begin(router);
        await WaitReview(router, reviewId);

        var canceled = await Call(router, "cancelPullReview", new { reviewId });
        Assert.True(canceled.Ok, Describe(canceled));
        Assert.False((await Call(router, "executePullReview", new { reviewId })).Ok);
        Assert.Equal(head, GitRemoteFixture.Head(fixture.CloneB));
        Assert.False(File.Exists(Path.Combine(fixture.CloneB, "remote_change.txt")));
        var jobs = Assert.IsType<JobsDto>((await Call(router, "getJobs", new { limit = 10 })).Data);
        Assert.Empty(jobs.Jobs);
    }

    [Fact]
    public async Task CancelDuringFetch_StopsReviewWithoutStartingJob()
    {
        using var fixture = GitRemoteFixture.Create();
        fixture.CommitAndPushFromA("remote ahead");
        var head = GitRemoteFixture.Head(fixture.CloneB);
        var config = TestAudit.NewConfig(fixture.Root);
        using var snapshots = new SnapshotService(config);
        var git = new BlockingFetchGitCli();
        var actions = new RepoActionService(git);
        using var jobs = new JobEngine(config, snapshots, actions: actions);
        using var review = new PullReviewService(snapshots, actions, jobs, CancellationToken.None);
        var started = review.Begin(new BeginPullReviewParams(new[] { "CF100A_Demo" }, new[] { "IMPL" }));
        Assert.True(started.Ok, Describe(started));
        var reviewId = Json(started).GetProperty("reviewId").GetString()!;
        await git.Started.Task.WaitAsync(TimeSpan.FromSeconds(30));

        var canceled = await review.CancelAsync(new PullReviewIdParams(reviewId), CancellationToken.None);
        Assert.True(canceled.Ok, Describe(canceled));
        var page = review.Get(new GetPullReviewParams(reviewId));
        Assert.True(page.Ok, Describe(page));
        Assert.Equal("CANCELED", Json(page).GetProperty("status").GetString());
        Assert.False(review.Execute(new PullReviewIdParams(reviewId)).Ok);
        Assert.Empty(Assert.IsType<JobsDto>(jobs.GetJobs(new GetJobsParams()).Data).Jobs);
        Assert.Equal(head, GitRemoteFixture.Head(fixture.CloneB));
        Assert.False(File.Exists(Path.Combine(fixture.CloneB, "remote_ahead.txt")));
    }

    [Fact]
    public async Task PreflightFetch_IsJournaledBeforeItTouchesGitMetadata()
    {
        using var fixture = GitRemoteFixture.Create();
        fixture.CommitAndPushFromA("remote ahead");
        var config = TestAudit.NewConfig(fixture.Root);
        var journal = new OperationJournal(config);
        var git = new ObservedPreflightGitCli(journal);
        var actions = new RepoActionService(git, journal: journal);
        var index = TestData.Index(fixture.Root, new ComponentSpec("CF100A_Demo", new[]
        {
            new RepoSpec("IMPL", fixture.CloneB, HeadSha: GitRemoteFixture.Head(fixture.CloneB))
        }));
        Assert.True(index.TryGetRepo("CF100A_Demo", "IMPL", out var repo));

        var result = await actions.ReviewPullAsync("CF100A_Demo", "IMPL", repo, CancellationToken.None);

        Assert.Equal("FAST_FORWARD", result.State);
        Assert.True(git.SawStartedBeforeFetch);
        var records = journal.ReadAll();
        Assert.Equal(2, records.Count);
        Assert.Equal(OperationJournal.StatusStarted, records[0].Status);
        Assert.Equal(OperationJournal.StatusDone, records[1].Status);
    }

    [Fact]
    public async Task Preflight_WhenTemporaryFetchRefCannotBeRemoved_ReportsFailure()
    {
        using var fixture = GitRemoteFixture.Create();
        fixture.CommitAndPushFromA("remote ahead");
        var head = GitRemoteFixture.Head(fixture.CloneB);
        var service = new RepoActionService(new FailTemporaryRefCleanupGitCli());
        var index = LocalIndex(fixture, head);
        Assert.True(index.TryGetRepo("CF100A_Demo", "IMPL", out var repo));

        var review = await service.ReviewPullAsync("CF100A_Demo", "IMPL", repo, CancellationToken.None);

        Assert.Equal("FAILED", review.State);
        Assert.Equal(BridgeErrorCodes.GitFailed, review.ErrorCode);
        Assert.Contains("清理失败", review.Message, StringComparison.Ordinal);
        Assert.Equal(head, GitRemoteFixture.Head(fixture.CloneB));
        Assert.NotEmpty(TestGit.Capture(fixture.CloneB, "for-each-ref", "--format=%(refname)", "refs/mbd/fetch"));
    }

    [Fact]
    public async Task Pull_RejectsRemoteChangedAfterReviewWithoutMovingHead()
    {
        using var fixture = GitRemoteFixture.Create();
        fixture.CommitAndPushFromA("first remote change");
        var head = GitRemoteFixture.Head(fixture.CloneB);
        var config = TestAudit.NewConfig(fixture.Root);
        using var snapshots = new SnapshotService(config);
        using var router = new HostCommandRouter(config, snapshots, new RecordingLauncher());
        Assert.True((await Call(router, "getSnapshot", null)).Ok);
        var reviewId = await Begin(router);
        Assert.Equal("READY", (await WaitReview(router, reviewId)).GetProperty("status").GetString());
        fixture.CommitAndPushFromA("second remote change");

        var submitted = await Call(router, "executePullReview", new { reviewId });
        Assert.True(submitted.Ok, Describe(submitted));
        var job = await WaitJob(router, Json(submitted).GetProperty("jobId").GetString()!);
        var item = Assert.Single(job.Items);
        Assert.Equal("FAILED", item.State);
        Assert.Equal(BridgeErrorCodes.ConcurrentChange, item.ErrorCode);
        Assert.Equal(head, GitRemoteFixture.Head(fixture.CloneB));
        Assert.False(File.Exists(Path.Combine(fixture.CloneB, "first_remote_change.txt")));
    }

    [Fact]
    public async Task Review_RejectsRepositoryBoundToDifferentOrigin()
    {
        using var fixture = GitRemoteFixture.Create();
        fixture.CommitAndPushFromA("remote ahead");
        var wrongRemote = Path.Combine(fixture.Root, "remote", "OtherComponent.git");
        TestGit.Run(fixture.Root, "clone", "--bare", "-q", fixture.BarePath, wrongRemote);
        TestGit.Run(fixture.CloneB, "remote", "set-url", "origin", wrongRemote);
        var head = GitRemoteFixture.Head(fixture.CloneB);
        var config = TestAudit.NewConfig(fixture.Root);
        using var snapshots = new SnapshotService(config);
        using var router = new HostCommandRouter(config, snapshots, new RecordingLauncher());
        Assert.True((await Call(router, "getSnapshot", null)).Ok);
        var reviewId = await Begin(router);

        var page = await WaitReview(router, reviewId);
        Assert.True(page.GetProperty("status").GetString() == "READY", page.ToString());
        Assert.True(page.GetProperty("items").GetArrayLength() == 1, page.ToString());
        var item = Assert.Single(page.GetProperty("items").EnumerateArray());

        Assert.Equal("FAILED", item.GetProperty("state").GetString());
        Assert.Equal(head, GitRemoteFixture.Head(fixture.CloneB));
    }

    [Fact]
    public async Task Pull_RejectsOriginChangedAfterReviewEvenWhenHeadsMatch()
    {
        using var fixture = GitRemoteFixture.Create();
        fixture.CommitAndPushFromA("remote ahead");
        var otherDirectory = Directory.CreateDirectory(Path.Combine(fixture.Root, "other-remote")).FullName;
        var otherRemote = Path.Combine(otherDirectory, Path.GetFileName(fixture.BarePath));
        TestGit.Run(fixture.Root, "clone", "--bare", "-q", fixture.BarePath, otherRemote);
        var head = GitRemoteFixture.Head(fixture.CloneB);
        var config = TestAudit.NewConfig(fixture.Root);
        using var snapshots = new SnapshotService(config);
        using var router = new HostCommandRouter(config, snapshots, new RecordingLauncher());
        Assert.True((await Call(router, "getSnapshot", null)).Ok);
        var reviewId = await Begin(router);
        var page = await WaitReview(router, reviewId);
        Assert.True(page.GetProperty("status").GetString() == "READY", page.ToString());
        Assert.Equal(0, page.GetProperty("items").GetArrayLength());
        TestGit.Run(fixture.CloneB, "remote", "set-url", "origin", otherRemote);

        var submitted = await Call(router, "executePullReview", new { reviewId });
        Assert.True(submitted.Ok, Describe(submitted));
        var job = await WaitJob(router, Json(submitted).GetProperty("jobId").GetString()!);
        Assert.Equal(BridgeErrorCodes.ConcurrentChange, Assert.Single(job.Items).ErrorCode);
        Assert.Equal(head, GitRemoteFixture.Head(fixture.CloneB));
    }

    [Fact]
    public async Task Pull_ConcurrentFetchHeadReplacement_DoesNotHideRemoteChange()
    {
        using var fixture = GitRemoteFixture.Create();
        fixture.CommitAndPushFromA("first remote");
        var firstRemote = GitRemoteFixture.BareHead(fixture.BarePath);
        var head = GitRemoteFixture.Head(fixture.CloneB);
        var git = new ReplaceFetchHeadGitCli(firstRemote);
        var service = new RepoActionService(git);
        var index = LocalIndex(fixture, head);
        Assert.True(index.TryGetRepo("CF100A_Demo", "IMPL", out var repo));
        var review = await service.ReviewPullAsync("CF100A_Demo", "IMPL", repo, CancellationToken.None);
        Assert.Equal("FAST_FORWARD", review.State);
        fixture.CommitAndPushFromA("second remote");

        var result = await service.RunAsync(Pull(), index, pullPlan: Plan(review, "FF"));

        Assert.False(result.Ok, Describe(result));
        Assert.Equal(BridgeErrorCodes.ConcurrentChange, result.Error!.Code);
        Assert.Equal(head, GitRemoteFixture.Head(fixture.CloneB));
    }

    [Fact]
    public async Task Rebase_BranchChangedDuringFileGuard_DoesNotMoveEitherBranch()
    {
        using var fixture = GitRemoteFixture.Create();
        File.WriteAllText(Path.Combine(fixture.CloneB, "local.txt"), "local");
        TestGit.CommitAll(fixture.CloneB, "local commit");
        var head = GitRemoteFixture.Head(fixture.CloneB);
        TestGit.Run(fixture.CloneB, "branch", "external-branch");
        File.AppendAllText(Path.Combine(fixture.CloneB, ".git", "info", "exclude"), "\nunrelated.bin\n");
        File.WriteAllText(Path.Combine(fixture.CloneB, "unrelated.bin"), "keep");
        fixture.CommitAndPushFromA("remote commit");
        var service = new RepoActionService(new SwitchDuringRebaseGuardGitCli());
        var index = LocalIndex(fixture, head);
        Assert.True(index.TryGetRepo("CF100A_Demo", "IMPL", out var repo));
        var review = await service.ReviewPullAsync("CF100A_Demo", "IMPL", repo, CancellationToken.None);
        Assert.Equal("DIVERGED", review.State);

        var result = await service.RunAsync(Pull(), index, pullPlan: Plan(review, "REBASE"));

        Assert.False(result.Ok, Describe(result));
        Assert.Equal(BridgeErrorCodes.ConcurrentChange, result.Error!.Code);
        Assert.Equal(head, TestGit.Capture(fixture.CloneB, "rev-parse", "refs/heads/main"));
        Assert.Equal(head, TestGit.Capture(fixture.CloneB, "rev-parse", "refs/heads/external-branch"));
    }

    [Fact]
    public async Task LegacySinglePull_RequiresPreflight()
    {
        using var fixture = GitRemoteFixture.Create();
        fixture.CommitAndPushFromA("remote ahead");
        var head = GitRemoteFixture.Head(fixture.CloneB);
        var config = TestAudit.NewConfig(fixture.Root);
        using var snapshots = new SnapshotService(config);
        using var router = new HostCommandRouter(config, snapshots, new RecordingLauncher());
        Assert.True((await Call(router, "getSnapshot", null)).Ok);

        var result = await Call(router, "runRepoAction",
            new { componentId = "CF100A_Demo", repoType = "IMPL", action = "PULL" });

        Assert.False(result.Ok, Describe(result));
        Assert.Equal(BridgeErrorCodes.ActionNotAllowed, result.Error!.Code);
        Assert.Equal(head, GitRemoteFixture.Head(fixture.CloneB));
    }

    [Fact]
    public async Task RebaseConflict_LeavesGitConflictForUserToContinueOrAbort()
    {
        using var fixture = GitRemoteFixture.Create();
        File.WriteAllText(Path.Combine(fixture.CloneB, "README.md"), "local conflict\n");
        TestGit.CommitAll(fixture.CloneB, "local conflict");
        File.WriteAllText(Path.Combine(fixture.CloneA, "README.md"), "remote conflict\n");
        TestGit.CommitAll(fixture.CloneA, "remote conflict");
        TestGit.Run(fixture.CloneA, "push", "-q", "origin", "main");
        var config = TestAudit.NewConfig(fixture.Root);
        using var snapshots = new SnapshotService(config);
        using var router = new HostCommandRouter(config, snapshots, new RecordingLauncher());
        Assert.True((await Call(router, "getSnapshot", null)).Ok);
        var reviewId = await Begin(router);
        var page = await WaitReview(router, reviewId);
        Assert.Equal("DIVERGED", Assert.Single(page.GetProperty("items").EnumerateArray()).GetProperty("state").GetString());
        Assert.True((await Choose(router, reviewId, "REBASE")).Ok);

        var submitted = await Call(router, "executePullReview", new { reviewId });
        Assert.True(submitted.Ok, Describe(submitted));
        var job = await WaitJob(router, Json(submitted).GetProperty("jobId").GetString()!);
        var item = Assert.Single(job.Items);
        Assert.Equal("FAILED", item.State);
        Assert.Contains("rebase --continue", item.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("rebase --abort", item.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("<<<<<<<", File.ReadAllText(Path.Combine(fixture.CloneB, "README.md")));
        Assert.NotEmpty(TestGit.Capture(fixture.CloneB, "diff", "--name-only", "--diff-filter=U"));
    }

    [Fact]
    public async Task FetchFailure_DoesNotPullCachedRemoteReference()
    {
        using var fixture = GitRemoteFixture.Create();
        fixture.CommitAndPushFromA("remote ahead");
        TestGit.Run(fixture.CloneB, "fetch", "-q", "origin");
        var head = GitRemoteFixture.Head(fixture.CloneB);
        TestGit.Run(fixture.CloneB, "remote", "set-url", "origin", Path.Combine(fixture.Root, "unreachable.git"));
        var config = TestAudit.NewConfig(fixture.Root);
        using var snapshots = new SnapshotService(config);
        using var router = new HostCommandRouter(config, snapshots, new RecordingLauncher());
        Assert.True((await Call(router, "getSnapshot", null)).Ok);
        var reviewId = await Begin(router);
        var page = await WaitReview(router, reviewId);
        var failed = Assert.Single(page.GetProperty("items").EnumerateArray());
        Assert.Equal("FAILED", failed.GetProperty("state").GetString());
        Assert.False(string.IsNullOrWhiteSpace(failed.GetProperty("message").GetString()));
        Assert.Equal(head, GitRemoteFixture.Head(fixture.CloneB));
        Assert.False(File.Exists(Path.Combine(fixture.CloneB, "remote_ahead.txt")));
    }

    [Fact]
    public async Task Pull_RejectsLocalHeadChangedAfterReview()
    {
        using var fixture = GitRemoteFixture.Create();
        fixture.CommitAndPushFromA("remote ahead");
        var config = TestAudit.NewConfig(fixture.Root);
        using var snapshots = new SnapshotService(config);
        using var router = new HostCommandRouter(config, snapshots, new RecordingLauncher());
        Assert.True((await Call(router, "getSnapshot", null)).Ok);
        var reviewId = await Begin(router);
        await WaitReview(router, reviewId);
        File.WriteAllText(Path.Combine(fixture.CloneB, "after-review.txt"), "new local commit");
        TestGit.CommitAll(fixture.CloneB, "after review");
        var newLocalHead = GitRemoteFixture.Head(fixture.CloneB);

        var submitted = await Call(router, "executePullReview", new { reviewId });
        Assert.True(submitted.Ok, Describe(submitted));
        var job = await WaitJob(router, Json(submitted).GetProperty("jobId").GetString()!);
        Assert.Equal(BridgeErrorCodes.ConcurrentChange, Assert.Single(job.Items).ErrorCode);
        Assert.Equal(newLocalHead, GitRemoteFixture.Head(fixture.CloneB));
        Assert.False(File.Exists(Path.Combine(fixture.CloneB, "remote_ahead.txt")));
    }

    [Fact]
    public async Task Rebase_DoesNotOverwriteIgnoredFile()
    {
        using var fixture = GitRemoteFixture.Create();
        File.AppendAllText(Path.Combine(fixture.CloneB, ".git", "info", "exclude"), "\nprotected.bin\n");
        var protectedPath = Path.Combine(fixture.CloneB, "protected.bin");
        File.WriteAllText(protectedPath, "local ignored content");
        File.WriteAllText(Path.Combine(fixture.CloneB, "local.txt"), "local");
        TestGit.CommitAll(fixture.CloneB, "local change");
        var localHead = GitRemoteFixture.Head(fixture.CloneB);
        File.WriteAllText(Path.Combine(fixture.CloneA, "protected.bin"), "remote tracked content");
        TestGit.CommitAll(fixture.CloneA, "remote change");
        TestGit.Run(fixture.CloneA, "push", "-q", "origin", "main");
        var config = TestAudit.NewConfig(fixture.Root);
        using var snapshots = new SnapshotService(config);
        using var router = new HostCommandRouter(config, snapshots, new RecordingLauncher());
        Assert.True((await Call(router, "getSnapshot", null)).Ok);
        var reviewId = await Begin(router);
        var page = await WaitReview(router, reviewId);
        Assert.Equal("DIVERGED", Assert.Single(page.GetProperty("items").EnumerateArray()).GetProperty("state").GetString());
        Assert.True((await Choose(router, reviewId, "REBASE")).Ok);

        var submitted = await Call(router, "executePullReview", new { reviewId });
        Assert.True(submitted.Ok, Describe(submitted));
        var job = await WaitJob(router, Json(submitted).GetProperty("jobId").GetString()!);
        Assert.NotEqual("OK", Assert.Single(job.Items).State);
        Assert.Equal(localHead, GitRemoteFixture.Head(fixture.CloneB));
        Assert.Equal("local ignored content", File.ReadAllText(protectedPath));
    }

    [Fact]
    public async Task MixedStrategies_ExecuteAndPersistPerRepository()
    {
        using var fixture = GitRemoteFixture.Create();
        var designRemote = Path.Combine(fixture.Root, "remote", "CF100A_Demo_Design.git");
        TestGit.Run(fixture.Root, "clone", "--bare", "-q", fixture.BarePath, designRemote);
        var design = Path.Combine(fixture.Root, "CF100A_Demo_Design");
        TestGit.Run(fixture.Root, "clone", "-q", designRemote, design);
        TestGit.ConfigureIdentity(design);
        File.WriteAllText(Path.Combine(fixture.CloneB, "local-impl.txt"), "impl");
        TestGit.CommitAll(fixture.CloneB, "impl change");
        File.WriteAllText(Path.Combine(design, "local-design.txt"), "design");
        TestGit.CommitAll(design, "design change");
        var implHead = GitRemoteFixture.Head(fixture.CloneB);
        var designHead = GitRemoteFixture.Head(design);
        fixture.CommitAndPushFromA("remote change");
        TestGit.Run(fixture.CloneA, "push", "-q", designRemote, "main");
        var remoteHead = GitRemoteFixture.BareHead(fixture.BarePath);
        var config = TestAudit.NewConfig(fixture.Root);
        using var snapshots = new SnapshotService(config);
        using var router = new HostCommandRouter(config, snapshots, new RecordingLauncher());
        Assert.True((await Call(router, "getSnapshot", null)).Ok);
        var started = await Call(router, "beginPullReview", new
        {
            componentIds = new[] { "CF100A_Demo" },
            repoTypes = new[] { "IMPL", "DESIGN" }
        });
        Assert.True(started.Ok, Describe(started));
        var reviewId = Json(started).GetProperty("reviewId").GetString()!;
        var page = await WaitReview(router, reviewId);
        Assert.Equal(2, page.GetProperty("items").GetArrayLength());
        var choices = await Call(router, "setPullReviewChoices", new
        {
            reviewId,
            decisions = new[]
            {
                new { componentId = "CF100A_Demo", repoType = "IMPL", strategy = "MERGE" },
                new { componentId = "CF100A_Demo", repoType = "DESIGN", strategy = "REBASE" }
            }
        });
        Assert.True(choices.Ok, Describe(choices));
        var submitted = await Call(router, "executePullReview", new { reviewId });
        Assert.True(submitted.Ok, Describe(submitted));
        var jobId = Json(submitted).GetProperty("jobId").GetString()!;
        var job = await WaitJob(router, jobId);

        Assert.Equal("SUCCESS", job.State);
        Assert.Equal(2, job.Items.Count);
        Assert.All(job.Items, item => Assert.Equal("OK", item.State));
        Assert.Equal(implHead, TestGit.Capture(fixture.CloneB, "rev-parse", "HEAD^1"));
        Assert.Equal(remoteHead, TestGit.Capture(fixture.CloneB, "rev-parse", "HEAD^2"));
        Assert.NotEqual(designHead, GitRemoteFixture.Head(design));
        Assert.Equal(remoteHead, TestGit.Capture(design, "rev-parse", "HEAD^"));
        Assert.True(File.Exists(Path.Combine(design, "local-design.txt")));
        var stored = Assert.Single(new JobStore(config).Load(), item => item.Id == jobId);
        var implPlan = Assert.Single(stored.Items, item => item.RepoType == "IMPL").PullPlan;
        var designPlan = Assert.Single(stored.Items, item => item.RepoType == "DESIGN").PullPlan;
        Assert.NotNull(implPlan?.OriginHash);
        Assert.NotNull(designPlan?.OriginHash);
        Assert.Equal(new StoredPullPlan(fixture.CloneB, "main", implHead, remoteHead, "MERGE"),
            implPlan! with { OriginHash = null });
        Assert.Equal(new StoredPullPlan(design, "main", designHead, remoteHead, "REBASE"),
            designPlan! with { OriginHash = null });
    }

    [Fact]
    public async Task LegacyBatchPull_CannotBypassPreflightAndStartAnyRepository()
    {
        using var fixture = GitRemoteFixture.Create();
        var design = Path.Combine(fixture.Root, "CF100A_Demo_Design");
        TestGit.Run(fixture.Root, "clone", "-q", fixture.BarePath, design);
        TestGit.ConfigureIdentity(design);
        File.WriteAllText(Path.Combine(design, "local.txt"), "diverged");
        TestGit.CommitAll(design, "local change");
        var implHead = GitRemoteFixture.Head(fixture.CloneB);
        var designHead = GitRemoteFixture.Head(design);
        fixture.CommitAndPushFromA("remote change");
        var config = TestAudit.NewConfig(fixture.Root);
        using var snapshots = new SnapshotService(config);
        using var router = new HostCommandRouter(config, snapshots, new RecordingLauncher());
        Assert.True((await Call(router, "getSnapshot", null)).Ok);

        var result = await Call(router, "runBatch", new
        {
            kind = "PULL", componentIds = new[] { "CF100A_Demo" }, repoTypes = new[] { "IMPL", "DESIGN" }
        });

        Assert.False(result.Ok, Describe(result));
        Assert.Equal(BridgeErrorCodes.ActionNotAllowed, result.Error?.Code);
        Assert.Contains("预检", result.Error!.Message, StringComparison.Ordinal);
        Assert.Equal(implHead, GitRemoteFixture.Head(fixture.CloneB));
        Assert.Equal(designHead, GitRemoteFixture.Head(design));
    }

    [Fact]
    public void RestartedInterruptedPull_DoesNotReplayOrReuseOldPlan()
    {
        using var fixture = GitRemoteFixture.Create();
        fixture.CommitAndPushFromA("remote ahead");
        var localHead = GitRemoteFixture.Head(fixture.CloneB);
        var remoteHead = GitRemoteFixture.BareHead(fixture.BarePath);
        var config = TestAudit.NewConfig(fixture.Root);
        var plan = new StoredPullPlan(fixture.CloneB, "main", localHead, remoteHead, "FF");
        var now = DateTime.UtcNow.ToString("O");
        var item = new StoredJobItem("CF100A_Demo", "IMPL", "CF100A_Demo_Impl", "RUNNING",
            now, null, null, null, localHead, null, null, PullPlan: plan);
        var stored = new StoredJob("interrupted-pull", "PULL", "RUNNING", now, now, null,
            new[] { item }, null, "test", "request", SourceWorkspaceRoot: fixture.Root);
        Assert.True(new JobStore(config).TrySave(new[] { stored }));
        using var snapshots = new SnapshotService(config);
        using var jobs = new JobEngine(config, snapshots);

        var result = jobs.GetJob(new GetJobParams(stored.Id));
        Assert.True(result.Ok, Describe(result));
        var restored = Assert.IsType<JobDto>(result.Data);
        Assert.Equal("INTERRUPTED", restored.State);
        Assert.Equal("INTERRUPTED", Assert.Single(restored.Items).State);
        var retry = jobs.RetryFailed(new RetryFailedParams(stored.Id, ConfirmUnknown: true));
        Assert.False(retry.Ok);
        Assert.Contains("重新发起 PULL 预检", retry.Error!.Message, StringComparison.Ordinal);
        Assert.Equal(plan, Assert.Single(Assert.Single(new JobStore(config).Load()).Items).PullPlan);
        Assert.Equal(localHead, GitRemoteFixture.Head(fixture.CloneB));
        Assert.False(File.Exists(Path.Combine(fixture.CloneB, "remote_ahead.txt")));
    }

    [Fact]
    public void RetryLegacyPullWithoutPlan_RequiresNewPreflight()
    {
        using var fixture = GitRemoteFixture.Create();
        var config = TestAudit.NewConfig(fixture.Root);
        var now = DateTime.UtcNow.ToString("O");
        var item = new StoredJobItem("CF100A_Demo", "IMPL", "CF100A_Demo_Impl", "FAILED",
            now, now, BridgeErrorCodes.GitFailed, "old failure", null, null, null);
        var stored = new StoredJob("legacy-pull", "PULL", "FAILED", now, now, now,
            new[] { item }, null, "test", "request", SourceWorkspaceRoot: fixture.Root);
        Assert.True(new JobStore(config).TrySave(new[] { stored }));
        using var snapshots = new SnapshotService(config);
        using var jobs = new JobEngine(config, snapshots);

        var retry = jobs.RetryFailed(new RetryFailedParams(stored.Id, ConfirmUnknown: true));

        Assert.False(retry.Ok, Describe(retry));
        Assert.Equal(BridgeErrorCodes.ActionNotAllowed, retry.Error!.Code);
    }

    [Fact]
    public async Task ReviewPages_AllEightHundredTargets_AndRejectsTwoHundredOneComponents()
    {
        using var workspace = new TempWorkspace();
        var config = TestAudit.NewConfig(workspace.Root);
        using var snapshots = new SnapshotService(config);
        using var router = new HostCommandRouter(config, snapshots, new RecordingLauncher());
        var components = Enumerable.Range(0, 200).Select(i => $"CF{i:00000}_Demo").ToArray();
        var started = await Call(router, "beginPullReview", new { componentIds = components });
        Assert.True(started.Ok, Describe(started));
        var reviewId = Json(started).GetProperty("reviewId").GetString()!;
        var first = await WaitReview(router, reviewId);
        Assert.Equal("READY", first.GetProperty("status").GetString());
        Assert.Equal(800, first.GetProperty("targetTotal").GetInt32());
        Assert.Equal(800, first.GetProperty("completed").GetInt32());
        Assert.Equal(800, first.GetProperty("total").GetInt32());
        var seen = new HashSet<string>();
        for (var offset = 0; offset < 800; offset += 100)
        {
            var result = await Call(router, "getPullReview", new { reviewId, offset, limit = 100 });
            Assert.True(result.Ok, Describe(result));
            var page = Json(result);
            Assert.True(JsonSerializer.SerializeToUtf8Bytes(page).Length < HostCommandRouter.MaxResponseBytes);
            Assert.Equal(100, page.GetProperty("items").GetArrayLength());
            foreach (var item in page.GetProperty("items").EnumerateArray())
            {
                Assert.Equal("FAILED", item.GetProperty("state").GetString());
                Assert.True(seen.Add(item.GetProperty("componentId").GetString() + "\0" + item.GetProperty("repoType").GetString()));
            }
            if (offset < 700) Assert.Equal(offset + 100, page.GetProperty("nextOffset").GetInt32());
            else Assert.Equal(JsonValueKind.Null, page.GetProperty("nextOffset").ValueKind);
        }
        Assert.Equal(800, seen.Count);
        var tooMany = await Call(router, "beginPullReview", new
        {
            componentIds = components.Append("CF99999_Demo").ToArray()
        });
        Assert.False(tooMany.Ok);
        Assert.Equal(BridgeErrorCodes.InvalidArgument, tooMany.Error?.Code);
    }

    [Fact]
    public async Task Pull_RejectsWorkingTreeChangeAfterReview()
    {
        using var fixture = GitRemoteFixture.Create();
        fixture.CommitAndPushFromA("remote ahead");
        var originalHead = GitRemoteFixture.Head(fixture.CloneB);
        var config = TestAudit.NewConfig(fixture.Root);
        using var snapshots = new SnapshotService(config);
        using var router = new HostCommandRouter(config, snapshots, new RecordingLauncher());
        Assert.True((await Call(router, "getSnapshot", null)).Ok);
        var reviewId = await Begin(router);
        await WaitReview(router, reviewId);
        File.WriteAllText(Path.Combine(fixture.CloneB, "after-review.txt"), "untracked change");

        var submitted = await Call(router, "executePullReview", new { reviewId });
        Assert.True(submitted.Ok, Describe(submitted));
        var job = await WaitJob(router, Json(submitted).GetProperty("jobId").GetString()!);
        Assert.Equal(BridgeErrorCodes.DirtyWorktree, Assert.Single(job.Items).ErrorCode);
        Assert.Equal(originalHead, GitRemoteFixture.Head(fixture.CloneB));
        Assert.Equal("untracked change", File.ReadAllText(Path.Combine(fixture.CloneB, "after-review.txt")));
    }

    [Fact]
    public async Task Rebase_DoesNotOverwriteIgnoredFileTouchedOnlyByIntermediateCommit()
    {
        using var fixture = GitRemoteFixture.Create();
        File.AppendAllText(Path.Combine(fixture.CloneB, ".git", "info", "exclude"), "\nprotected.bin\n");
        var protectedPath = Path.Combine(fixture.CloneB, "protected.bin");
        File.WriteAllText(protectedPath, "intermediate tracked content");
        TestGit.Run(fixture.CloneB, "add", "-f", "protected.bin");
        TestGit.Run(fixture.CloneB, "commit", "-q", "-m", "add intermediate");
        TestGit.Run(fixture.CloneB, "rm", "-q", "protected.bin");
        TestGit.Run(fixture.CloneB, "commit", "-q", "-m", "remove intermediate");
        File.WriteAllText(protectedPath, "local ignored content");
        var localHead = GitRemoteFixture.Head(fixture.CloneB);
        fixture.CommitAndPushFromA("remote change");
        var config = TestAudit.NewConfig(fixture.Root);
        using var snapshots = new SnapshotService(config);
        using var router = new HostCommandRouter(config, snapshots, new RecordingLauncher());
        Assert.True((await Call(router, "getSnapshot", null)).Ok);
        var reviewId = await Begin(router);
        var page = await WaitReview(router, reviewId);
        Assert.Equal("DIVERGED", Assert.Single(page.GetProperty("items").EnumerateArray()).GetProperty("state").GetString());
        Assert.True((await Choose(router, reviewId, "REBASE")).Ok);

        var submitted = await Call(router, "executePullReview", new { reviewId });
        Assert.True(submitted.Ok, Describe(submitted));
        var job = await WaitJob(router, Json(submitted).GetProperty("jobId").GetString()!);
        Assert.Equal(BridgeErrorCodes.WorktreeOverwrite, Assert.Single(job.Items).ErrorCode);
        Assert.Equal(localHead, GitRemoteFixture.Head(fixture.CloneB));
        Assert.Equal("local ignored content", File.ReadAllText(protectedPath));
    }

    private static async Task<string> Begin(HostCommandRouter router)
    {
        var result = await Call(router, "beginPullReview", new
        {
            componentIds = new[] { "CF100A_Demo" },
            repoTypes = new[] { "IMPL" }
        });
        Assert.True(result.Ok, Describe(result));
        return Json(result).GetProperty("reviewId").GetString()!;
    }

    private static Task<CommandResult> Choose(HostCommandRouter router, string reviewId, string strategy) =>
        Call(router, "setPullReviewChoices", new
        {
            reviewId,
            decisions = new[] { new { componentId = "CF100A_Demo", repoType = "IMPL", strategy } }
        });

    private static async Task<JsonElement> WaitReview(HostCommandRouter router, string reviewId)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        while (true)
        {
            var result = await Call(router, "getPullReview", new { reviewId, offset = 0, limit = 50 });
            Assert.True(result.Ok, Describe(result));
            var page = Json(result);
            if (page.GetProperty("status").GetString() != "PREPARING") return page;
            await Task.Delay(50, timeout.Token);
        }
    }

    private static async Task<JobDto> WaitJob(HostCommandRouter router, string jobId)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        while (true)
        {
            var result = await Call(router, "getJob", new { jobId });
            Assert.True(result.Ok, Describe(result));
            var job = Assert.IsType<JobDto>(result.Data);
            if (job.State is not ("PENDING" or "RUNNING")) return job;
            await Task.Delay(50, timeout.Token);
        }
    }

    private static Task<CommandResult> Call(HostCommandRouter router, string method, object? parameters) =>
        router.DispatchAsync(method, parameters is null ? null : JsonSerializer.SerializeToElement(parameters, WebJson), CancellationToken.None);

    private static JsonElement Json(CommandResult result) => JsonSerializer.SerializeToElement(result.Data, WebJson);

    private static string Describe(CommandResult result) => JsonSerializer.Serialize(result, WebJson);

    private static SnapshotIndex LocalIndex(GitRemoteFixture fixture, string head) =>
        TestData.Index(fixture.Root, new ComponentSpec("CF100A_Demo", new[]
        {
            new RepoSpec("IMPL", fixture.CloneB, HeadSha: head)
        }));

    private static RunRepoActionParams Pull() => new("CF100A_Demo", "IMPL", "PULL");

    private static StoredPullPlan Plan(PullPreflightItem review, string strategy) =>
        new(review.LocalPath!, review.Branch!, review.LocalHead!, review.RemoteHead!, strategy, review.OriginHash);

    private sealed class ReplaceFetchHeadGitCli(string staleHead) : GitCli
    {
        private int _fetchCount;

        public override async Task<GitResult> RunAsync(string workingDirectory, IReadOnlyList<string> arguments,
            CancellationToken cancellationToken = default, TimeSpan? timeout = null,
            IReadOnlyDictionary<string, string>? extraEnvironment = null)
        {
            var result = await base.RunAsync(workingDirectory, arguments, cancellationToken, timeout, extraEnvironment);
            if (arguments.Contains("fetch") && result.Success && ++_fetchCount == 2)
                File.WriteAllText(Path.Combine(workingDirectory, ".git", "FETCH_HEAD"),
                    staleHead + "\t\tbranch 'main' of origin\n");
            return result;
        }
    }

    private sealed class FailTemporaryRefCleanupGitCli : GitCli
    {
        public override Task<GitResult> RunAsync(string workingDirectory, IReadOnlyList<string> arguments,
            CancellationToken cancellationToken = default, TimeSpan? timeout = null,
            IReadOnlyDictionary<string, string>? extraEnvironment = null)
        {
            if (arguments.Count > 2 && arguments[0] == "update-ref" && arguments[1] == "-d"
                && arguments[2].StartsWith("refs/mbd/fetch/", StringComparison.Ordinal))
                return Task.FromResult(GitResult.Fail("injected cleanup failure"));
            return base.RunAsync(workingDirectory, arguments, cancellationToken, timeout, extraEnvironment);
        }
    }

    private sealed class SwitchDuringRebaseGuardGitCli : GitCli
    {
        private bool _switched;

        public override async Task<GitResult> RunAsync(string workingDirectory, IReadOnlyList<string> arguments,
            CancellationToken cancellationToken = default, TimeSpan? timeout = null,
            IReadOnlyDictionary<string, string>? extraEnvironment = null)
        {
            var result = await base.RunAsync(workingDirectory, arguments, cancellationToken, timeout, extraEnvironment);
            if (!_switched && arguments.Contains("diff") && arguments.Contains("--no-renames"))
            {
                _switched = true;
                TestGit.Run(workingDirectory, "switch", "-q", "external-branch");
            }
            return result;
        }
    }

    private sealed class BlockingFetchGitCli : GitCli
    {
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override async Task<GitResult> RunAsync(string workingDirectory, IReadOnlyList<string> arguments,
            CancellationToken cancellationToken = default, TimeSpan? timeout = null,
            IReadOnlyDictionary<string, string>? extraEnvironment = null)
        {
            if (!arguments.Contains("fetch"))
                return await base.RunAsync(workingDirectory, arguments, cancellationToken, timeout, extraEnvironment);
            Started.TrySetResult();
            try
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            }
            catch (OperationCanceledException)
            {
                return GitResult.Cancelled();
            }
            throw new InvalidOperationException("The blocking test fetch unexpectedly completed.");
        }
    }

    private sealed class ObservedPreflightGitCli(OperationJournal journal) : GitCli
    {
        public bool SawStartedBeforeFetch { get; private set; }

        public override Task<GitResult> RunAsync(string workingDirectory, IReadOnlyList<string> arguments,
            CancellationToken cancellationToken = default, TimeSpan? timeout = null,
            IReadOnlyDictionary<string, string>? extraEnvironment = null)
        {
            if (arguments.Contains("fetch"))
                SawStartedBeforeFetch = journal.ReadUnresolved().Any(entry => entry.Action == "FETCH");
            return base.RunAsync(workingDirectory, arguments, cancellationToken, timeout, extraEnvironment);
        }
    }
}
