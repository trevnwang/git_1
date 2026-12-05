using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using MbdGitTool.Core.Contracts;
using MbdGitTool.Host.Bridge;
using MbdGitTool.Host.Services;

namespace MbdGitTool.Host.Tests;

public sealed class JobRestartHandoffTests
{
    [Fact]
    public async Task PrepareForRestart_CancelsActiveWorkPersistsOutcomesAndDoesNotRequeue()
    {
        using var sandbox = new JobSandbox();
        var git = new BlockingGit();
        var config = sandbox.Config();
        using var snapshots = new SnapshotService(config, new LocalScanner(git));
        using var engine = new JobEngine(config, snapshots, git);

        var active = Assert.IsType<RunBatchResultDto>(engine.RunBatch(Batch()).Data);
        await git.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var queued = Assert.IsType<RunBatchResultDto>(engine.RunBatch(Batch()).Data);

        Assert.True(await Prepare(engine).WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.True(git.CancellationObserved);
        var saved = new JobStore(config).Load();
        Assert.Equal("INTERRUPTED", Assert.Single(saved, job => job.Id == active.JobId).State);
        Assert.Equal("CANCELED", Assert.Single(saved, job => job.Id == queued.JobId).State);
        Assert.All(saved.SelectMany(job => job.Items), item => Assert.Equal("CANCELED", item.State));
        var callsBeforeReplacement = git.Calls;

        using var replacementSnapshots = new SnapshotService(config, new LocalScanner(git));
        using var replacementEngine = new JobEngine(config, replacementSnapshots, git);
        var restored = Assert.IsType<JobsDto>(replacementEngine.GetJobs(new GetJobsParams()).Data).Jobs;
        Assert.Equal("INTERRUPTED", Assert.Single(restored, job => job.Id == active.JobId).State);
        Assert.Equal("CANCELED", Assert.Single(restored, job => job.Id == queued.JobId).State);
        await Task.Delay(100);
        Assert.Equal(callsBeforeReplacement, git.Calls);
    }

    [Fact]
    public async Task GitCall_AlreadyCanceledDoesNotStartANewProcess()
    {
        using var sandbox = new JobSandbox();
        using var canceled = new CancellationTokenSource();
        canceled.Cancel();
        var git = new GitCli { GitExecutable = Path.Combine(sandbox.DirectoryPath, "does-not-exist.exe") };

        var result = await git.RunAsync(sandbox.Workspace, new[] { "status" }, canceled.Token);

        Assert.True(result.Canceled);
    }

    [Fact]
    public async Task PrepareForRestart_ReportsJobPersistenceFailure()
    {
        using var sandbox = new JobSandbox();
        var git = new BlockingGit();
        var config = sandbox.Config();
        using var snapshots = new SnapshotService(config, new LocalScanner(git));
        using var engine = new JobEngine(config, snapshots, git);
        Assert.True(engine.RunBatch(Batch()).Ok);
        await git.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        using var held = new FileStream(new JobStore(config).FilePath, FileMode.Open, FileAccess.Read, FileShare.None);

        Assert.False(await Prepare(engine).WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.True(git.CancellationObserved);
    }

    [Fact]
    public void RunBatch_PersistenceFailureDoesNotAcceptOrStartUnrecordedWork()
    {
        using var sandbox = new JobSandbox();
        var impossibleJobsDirectory = Path.Combine(sandbox.DirectoryPath, "not-a-directory");
        File.WriteAllText(impossibleJobsDirectory, "fixture");
        var config = sandbox.Config() with { JobsRoot = impossibleJobsDirectory };
        var git = new BlockingGit();
        using var snapshots = new SnapshotService(config, new LocalScanner(git));
        using var engine = new JobEngine(config, snapshots, git);

        var result = engine.RunBatch(Batch());

        Assert.False(result.Ok);
        Assert.Equal(BridgeErrorCodes.IoError, result.Error?.Code);
        Assert.False(git.Entered.Task.IsCompleted);
        Assert.Empty(Assert.IsType<JobsDto>(engine.GetJobs(new GetJobsParams()).Data).Jobs);
    }

    [Fact]
    public void UnreadableJobHistory_BlocksNewWorkAndReloadsWithoutLosingRecords()
    {
        using var sandbox = new JobSandbox();
        var config = sandbox.Config();
        var store = new JobStore(config);
        var now = DateTime.UtcNow.ToString("O");
        Assert.True(store.TrySave(Enumerable.Range(0, 201)
            .Select(index => StoredFixture("saved-" + index, "PENDING", "PENDING", now)).ToList()));
        var git = new BlockingGit();
        using var snapshots = new SnapshotService(config, new LocalScanner(git));
        using var engine = new JobEngine(config, snapshots, git);
        using (var held = new FileStream(store.FilePath, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            var read = engine.GetJobs(new GetJobsParams());
            Assert.False(read.Ok);
            Assert.Equal(BridgeErrorCodes.IoError, read.Error?.Code);
            var submit = engine.RunBatch(Batch());
            Assert.False(submit.Ok);
            Assert.Equal(BridgeErrorCodes.IoError, submit.Error?.Code);
            Assert.False(git.Entered.Task.IsCompleted);
        }

        var restored = Assert.IsType<JobsDto>(engine.GetJobs(Page(200, 0)).Data);
        Assert.Equal(201, restored.Total);
        Assert.True(engine.RunBatch(Batch()).Ok);
        Assert.Equal(202, store.Load().Count);
    }

    [Fact]
    public void CorruptJobHistory_IsNotOverwrittenByNewWork()
    {
        using var sandbox = new JobSandbox();
        var config = sandbox.Config();
        var store = new JobStore(config);
        Directory.CreateDirectory(store.DirectoryPath);
        File.WriteAllText(store.FilePath, "{not-json");
        var git = new BlockingGit();
        using (var snapshots = new SnapshotService(config, new LocalScanner(git)))
        using (var engine = new JobEngine(config, snapshots, git))
        {
            var read = engine.GetJobs(new GetJobsParams());
            var submit = engine.RunBatch(Batch());

            Assert.Equal(BridgeErrorCodes.IoError, read.Error?.Code);
            Assert.Equal(BridgeErrorCodes.IoError, submit.Error?.Code);
            Assert.False(git.Entered.Task.IsCompleted);
            Assert.Equal("{not-json", File.ReadAllText(store.FilePath));
        }

        Assert.Equal("{not-json", File.ReadAllText(store.FilePath));
    }

    [Theory]
    [InlineData("retry")]
    [InlineData("undo")]
    public void ExistingJobFollowUp_PersistenceFailureDoesNotAcceptWork(string operation)
    {
        using var sandbox = new JobSandbox();
        var config = sandbox.Config();
        SeedJob(config, "original", operation == "undo" ? "CREATE" : "DELETE",
            operation == "undo" ? "SUCCESS" : "FAILED", sandbox.Workspace);
        var git = new BlockingGit();
        using var snapshots = new SnapshotService(config, new LocalScanner(git));
        using var engine = new JobEngine(config, snapshots, git);
        Assert.True(engine.GetJob(new GetJobParams("original")).Ok);
        using var held = new FileStream(new JobStore(config).FilePath, FileMode.Open, FileAccess.Read, FileShare.None);

        var result = operation == "undo"
            ? engine.RunCreateUndo("original")
            : engine.RetryFailed(new RetryFailedParams("original"));

        Assert.False(result.Ok);
        Assert.Equal(BridgeErrorCodes.IoError, result.Error?.Code);
        Assert.False(git.Entered.Task.IsCompleted);
        var jobs = Assert.IsType<JobsDto>(engine.GetJobs(new GetJobsParams()).Data);
        Assert.Equal("original", Assert.Single(jobs.Jobs).Id);
    }

    [Fact]
    public async Task Handoff_TimeoutKeepsJobsBlockedUntilCancellationIgnoringWorkActuallyEnds()
    {
        using var sandbox = new JobSandbox();
        var git = new DelayedCancellationGit();
        var config = sandbox.Config();
        using var snapshots = new SnapshotService(config, new LocalScanner(git));
        using var engine = new JobEngine(config, snapshots, git);
        Assert.True(engine.RunBatch(Batch()).Ok);
        await git.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));

        var settled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var watch = Stopwatch.StartNew();
        var handoff = RestartCoordinator.HandoffWithSettlementAsync(
            _ => Task.FromResult<Func<bool, CancellationToken, Task>?>((_, _) => Task.CompletedTask),
            engine.PrepareForRestartAsync,
            engine.ResumeAfterRestartFailure,
            _ => true,
            () => settled.TrySetResult(),
            TimeSpan.FromMilliseconds(100), CancellationToken.None);
        try
        {
            Assert.False(await handoff.WaitAsync(TimeSpan.FromSeconds(3)));
            Assert.True(watch.Elapsed < TimeSpan.FromSeconds(3));
            Assert.False(settled.Task.IsCompleted);
            engine.ResumeAfterRestartFailure();
            Assert.Equal(BridgeErrorCodes.ActionNotAllowed, engine.RunBatch(Batch()).Error?.Code);

            git.Release.TrySetResult();
            await settled.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.True(engine.RunBatch(Batch()).Ok);
        }
        finally
        {
            git.Release.TrySetResult();
        }
    }

    [Fact]
    public async Task NewJobs_PersistNormalizedSourceWorkspace()
    {
        using var sandbox = new JobSandbox();
        var git = new BlockingGit();
        var config = sandbox.Config() with { WorkspaceRoot = Path.Combine(sandbox.Workspace, ".") };
        using var snapshots = new SnapshotService(config, new LocalScanner(git));
        using var engine = new JobEngine(config, snapshots, git);
        var accepted = Assert.IsType<RunBatchResultDto>(engine.RunBatch(Batch()).Data);
        await git.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));

        using var document = JsonDocument.Parse(File.ReadAllText(new JobStore(config).FilePath));
        var saved = document.RootElement.GetProperty("jobs").EnumerateArray()
            .Single(job => job.GetProperty("id").GetString() == accepted.JobId);
        Assert.True(saved.TryGetProperty("sourceWorkspaceRoot", out var source));
        Assert.Equal(Path.GetFullPath(sandbox.Workspace).TrimEnd(Path.DirectorySeparatorChar),
            source.GetString(), ignoreCase: true);
    }

    [Fact]
    public void RetryDelete_RejectsDifferentWorkspaceEvenWithUnknownResultConfirmation()
    {
        using var sandbox = new JobSandbox();
        var config = sandbox.Config();
        SeedJob(config, "delete-other", "DELETE", "FAILED", Path.Combine(sandbox.DirectoryPath, "old-workspace"));
        var git = new BlockingGit();
        using var snapshots = new SnapshotService(config, new LocalScanner(git));
        using var engine = new JobEngine(config, snapshots, git);

        var result = engine.RetryFailed(new RetryFailedParams("delete-other", ConfirmUnknown: true));

        Assert.Equal(BridgeErrorCodes.ActionNotAllowed, result.Error?.Code);
        Assert.Contains("工作区", result.Error!.Message, StringComparison.Ordinal);
        Assert.Single(new JobStore(config).Load());
    }

    [Fact]
    public void Retry_RejectsLegacyJobWithUnknownWorkspaceDespiteConfirmation()
    {
        using var sandbox = new JobSandbox();
        var config = sandbox.Config();
        SeedJob(config, "legacy", "DELETE", "INTERRUPTED", sourceWorkspace: null);
        var git = new BlockingGit();
        using var snapshots = new SnapshotService(config, new LocalScanner(git));
        using var engine = new JobEngine(config, snapshots, git);

        var result = engine.RetryFailed(new RetryFailedParams("legacy", ConfirmUnknown: true));

        Assert.Equal(BridgeErrorCodes.ActionNotAllowed, result.Error?.Code);
        Assert.Contains("人工", result.Error!.Message, StringComparison.Ordinal);
        Assert.Single(new JobStore(config).Load());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void UndoCreate_RejectsDifferentOrUnknownWorkspace(bool otherWorkspace)
    {
        using var sandbox = new JobSandbox();
        var config = sandbox.Config();
        var source = otherWorkspace ? Path.Combine(sandbox.DirectoryPath, "old-workspace") : null;
        SeedJob(config, "create", "CREATE", "SUCCESS", source);
        var git = new BlockingGit();
        using var snapshots = new SnapshotService(config, new LocalScanner(git));
        using var engine = new JobEngine(config, snapshots, git);

        var result = engine.RunCreateUndo("create");

        Assert.Equal(BridgeErrorCodes.ActionNotAllowed, result.Error?.Code);
        Assert.Contains("人工", result.Error!.Message, StringComparison.Ordinal);
        Assert.Single(new JobStore(config).Load());
    }

    [Fact]
    public void Retry_AllowsEquivalentNormalizedWorkspace()
    {
        using var sandbox = new JobSandbox();
        var config = sandbox.Config();
        SeedJob(config, "same-workspace", "FETCH", "FAILED",
            Path.Combine(sandbox.Workspace.ToUpperInvariant(), "."));
        var git = new BlockingGit();
        using var snapshots = new SnapshotService(config, new LocalScanner(git));
        using var engine = new JobEngine(config, snapshots, git);

        var result = engine.RetryFailed(new RetryFailedParams("same-workspace"));

        Assert.True(result.Ok, result.Error?.Message);
        Assert.True(Assert.IsType<RetryFailedResultDto>(result.Data).Accepted);
    }

    [Theory]
    [InlineData("CANCELED", null)]
    [InlineData("FAILED", BridgeErrorCodes.Timeout)]
    [InlineData("FAILED", BridgeErrorCodes.Internal)]
    public void Retry_StartedItemWithUncertainOutcomeRequiresConfirmation(string state, string? errorCode)
    {
        using var sandbox = new JobSandbox();
        var config = sandbox.Config();
        SeedJob(config, "uncertain", "DELETE", state, sandbox.Workspace, errorCode);
        var git = new BlockingGit();
        using var snapshots = new SnapshotService(config, new LocalScanner(git));
        using var engine = new JobEngine(config, snapshots, git);

        var blocked = engine.RetryFailed(new RetryFailedParams("uncertain"));

        Assert.False(blocked.Ok);
        Assert.Equal(BridgeErrorCodes.ConfirmRequired, blocked.Error?.Code);
        Assert.Contains("核对", blocked.Error!.Message, StringComparison.Ordinal);
        Assert.Single(new JobStore(config).Load());
        var item = Assert.Single(Assert.IsType<JobDto>(engine.GetJob(new GetJobParams("uncertain")).Data).Items);
        Assert.NotNull(item.StartedAt);
        Assert.Equal(errorCode, item.ErrorCode);

        var confirmed = engine.RetryFailed(new RetryFailedParams("uncertain", ConfirmUnknown: true));

        Assert.True(confirmed.Ok, confirmed.Error?.Message);
        Assert.True(Assert.IsType<RetryFailedResultDto>(confirmed.Data).Accepted);
    }

    [Fact]
    public void Retry_CanceledUnstartedItemDoesNotRequireConfirmation()
    {
        using var sandbox = new JobSandbox();
        var config = sandbox.Config();
        SeedJob(config, "not-started", "DELETE", "CANCELED", sandbox.Workspace, started: false);
        var git = new BlockingGit();
        using var snapshots = new SnapshotService(config, new LocalScanner(git));
        using var engine = new JobEngine(config, snapshots, git);
        var item = Assert.Single(Assert.IsType<JobDto>(engine.GetJob(new GetJobParams("not-started")).Data).Items);
        Assert.Null(item.StartedAt);
        Assert.Null(item.ErrorCode);

        var retry = engine.RetryFailed(new RetryFailedParams("not-started"));

        Assert.True(retry.Ok, retry.Error?.Message);
        Assert.True(Assert.IsType<RetryFailedResultDto>(retry.Data).Accepted);
    }

    [Fact]
    public void UndoCreate_SameWorkspaceRemainsPossibleAfterHistoryRoundTrip()
    {
        using var sandbox = new JobSandbox();
        var config = sandbox.Config();
        SeedJob(config, "create-same", "CREATE", "SUCCESS", sandbox.Workspace);
        var git = new BlockingGit();
        using (var snapshots = new SnapshotService(config, new LocalScanner(git)))
        using (var engine = new JobEngine(config, snapshots, git))
        {
            Assert.True(engine.GetJob(new GetJobParams("create-same")).Ok);
        }

        using var replacementSnapshots = new SnapshotService(config, new LocalScanner(git));
        using var replacement = new JobEngine(config, replacementSnapshots, git);
        var restored = Assert.IsType<JobDto>(replacement.GetJob(new GetJobParams("create-same")).Data);
        Assert.Equal("fixture-head", Assert.Single(restored.Items).ExpectHead);
        var result = replacement.RunCreateUndo("create-same");

        Assert.True(result.Ok, result.Error?.Message);
        Assert.True(Assert.IsType<RunBatchResultDto>(result.Data).Accepted);
    }

    [Fact]
    public async Task MoreThanTwoHundredActiveJobs_SurviveRestartAndAreAllBrowsable()
    {
        using var sandbox = new JobSandbox();
        var git = new BlockingGit();
        var config = sandbox.Config();
        using var snapshots = new SnapshotService(config, new LocalScanner(git));
        using var engine = new JobEngine(config, snapshots, git);
        var acceptedIds = new List<string>
        {
            Assert.IsType<RunBatchResultDto>(engine.RunBatch(Batch()).Data).JobId
        };
        await git.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        for (var index = 0; index < 200; index++)
        {
            var accepted = engine.RunBatch(Batch());
            Assert.True(accepted.Ok, $"Job {index + 2} in {Path.GetFileName(sandbox.DirectoryPath)} was not accepted: {accepted.Error?.Code}, {accepted.Error?.Message}");
            acceptedIds.Add(Assert.IsType<RunBatchResultDto>(accepted.Data).JobId);
        }

        var store = new JobStore(config);
        var before = store.Load();
        var inMemoryBefore = Assert.IsType<JobsDto>(engine.GetJobs(Page(1, 0)).Data);
        Assert.True(before.Count == 201,
            $"Expected 201 persisted jobs; persisted={before.Count}, in-memory={inMemoryBefore.Total}, " +
            $"last accepted persisted={before.Any(job => job.Id == acceptedIds[^1])}, " +
            $"persisted states={string.Join(",", before.GroupBy(job => job.State).Select(group => group.Key + ":" + group.Count()))}");
        Assert.Equal(201, before.Select(job => job.Id).Distinct().Count());
        Assert.All(acceptedIds, id => Assert.Contains(before, job => job.Id == id));

        Assert.True(await engine.PrepareForRestartAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(20)));
        var after = store.Load();
        Assert.Equal(201, after.Count);
        Assert.Equal("INTERRUPTED", Assert.Single(after, job => job.Id == acceptedIds[0]).State);
        Assert.Equal(200, after.Count(job => job.State == "CANCELED"));
        var callsBeforeReplacement = git.Calls;
        engine.Dispose();

        using var replacementSnapshots = new SnapshotService(config, new LocalScanner(git));
        using var replacement = new JobEngine(config, replacementSnapshots, git);
        var firstPage = Assert.IsType<JobsDto>(replacement.GetJobs(Page(200, 0)).Data);
        var secondPage = Assert.IsType<JobsDto>(replacement.GetJobs(Page(200, 200)).Data);
        var restoredIds = firstPage.Jobs.Concat(secondPage.Jobs).Select(job => job.Id).ToList();
        Assert.Equal(201, restoredIds.Distinct().Count());
        Assert.All(acceptedIds, id => Assert.Contains(id, restoredIds));
        Assert.Single(secondPage.Jobs);
        Assert.Equal(201, store.Load().Count);
        await Task.Delay(100);
        Assert.Equal(callsBeforeReplacement, git.Calls);
    }

    [Fact]
    public async Task ConcurrentEnqueueAndWritePreflight_PreserveEveryAcceptedJob()
    {
        using var sandbox = new JobSandbox();
        InitLocalRepo(sandbox, commit: true);
        var config = sandbox.Config();
        var now = DateTime.UtcNow.ToString("O");
        var history = Enumerable.Range(0, 2500)
            .Select(index => StoredFixture("retained-" + index, "INTERRUPTED", "INTERRUPTED", now))
            .ToList();
        Assert.True(new JobStore(config).TrySave(history));
        var git = new GatedPreflightGit();
        using var snapshots = new SnapshotService(config);
        await snapshots.RefreshAsync(CancellationToken.None);
        using var engine = new JobEngine(config, snapshots, git);
        var original = engine.RunBatch(MutationBatch("CREATE", new { branch = "preflight-race", confirm = true }));
        Assert.True(original.Ok, original.Error?.Message);
        var originalId = Assert.IsType<RunBatchResultDto>(original.Data).JobId;
        await git.Entered.Task.WaitAsync(TimeSpan.FromSeconds(10));

        var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var submissions = Enumerable.Range(0, 20).Select(_ => Task.Run(async () =>
        {
            await start.Task;
            var result = engine.RunBatch(MutationBatch("CREATE", new { branch = "queued-race", confirm = true }));
            Assert.True(result.Ok, result.Error?.Message);
            return Assert.IsType<RunBatchResultDto>(result.Data).JobId;
        })).ToArray();
        start.TrySetResult();
        git.Release.TrySetResult();
        var accepted = await Task.WhenAll(submissions).WaitAsync(TimeSpan.FromSeconds(60));
        var originalJob = await WaitForJob(engine, originalId);

        Assert.Equal("SUCCESS", originalJob.State);
        var savedIds = new JobStore(config).Load().Select(job => job.Id).ToHashSet(StringComparer.Ordinal);
        Assert.All(accepted, id => Assert.Contains(id, savedIds));
    }

    [Fact]
    public async Task WritePreflight_DoesNotPersistInsideAnotherJobTransaction()
    {
        using var sandbox = new JobSandbox();
        InitLocalRepo(sandbox, commit: true);
        var config = sandbox.Config();
        var store = new JobStore(config);
        var git = new GatedPreflightGit();
        using var snapshots = new SnapshotService(config);
        await snapshots.RefreshAsync(CancellationToken.None);
        using var engine = new JobEngine(config, snapshots, git);
        var submitted = engine.RunBatch(MutationBatch("CREATE", new { branch = "preflight-race", confirm = true }));
        Assert.True(submitted.Ok, submitted.Error?.Message);
        var id = Assert.IsType<RunBatchResultDto>(submitted.Data).JobId;
        await git.Entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Null(Assert.Single(store.Load(), entry => entry.Id == id).Items[0].PreHead);
        var sync = typeof(JobEngine).GetField("_sync", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(engine)!;
        var wroteDuringTransaction = false;

        lock (sync)
        {
            git.Release.TrySetResult();
            var watch = Stopwatch.StartNew();
            while (watch.Elapsed < TimeSpan.FromSeconds(1))
            {
                var saved = Assert.Single(store.Load(), entry => entry.Id == id);
                if (saved.Items[0].PreHead is not null)
                {
                    wroteDuringTransaction = true;
                    break;
                }
                Thread.Sleep(10);
            }
        }

        Assert.False(wroteDuringTransaction);
        Assert.Equal("SUCCESS", (await WaitForJob(engine, id)).State);
    }

    [Fact]
    public void Recovery_PublishesConvertedJobsOnceAfterPersistenceAndOutsideEngineLock()
    {
        using var sandbox = new JobSandbox();
        var config = sandbox.Config();
        SeedUnfinishedJobs(config);
        using var snapshots = new SnapshotService(config);
        using var engine = new JobEngine(config, snapshots);
        var events = new List<JobUpdatedEventDto>();
        var reentrantReadsCompleted = true;
        var persistedBeforeCallback = true;
        engine.EventSink = payload =>
        {
            var updated = Assert.IsType<JobUpdatedEventDto>(payload);
            var reentrantRead = Task.Run(() => engine.GetJob(new GetJobParams(updated.JobId)).Ok);
            reentrantReadsCompleted &= reentrantRead.Wait(TimeSpan.FromSeconds(1)) && reentrantRead.Result;
            var saved = new JobStore(config).Load().Single(job => job.Id == updated.JobId);
            persistedBeforeCallback &= saved.State == updated.State;
            events.Add(updated);
        };

        Assert.True(engine.GetJobs(new GetJobsParams()).Ok);
        Assert.True(engine.GetJobs(new GetJobsParams()).Ok);

        Assert.True(reentrantReadsCompleted);
        Assert.True(persistedBeforeCallback);
        Assert.Equal(2, events.Count);
        Assert.Equal("INTERRUPTED", Assert.Single(events, e => e.JobId == "was-running").State);
        Assert.Equal("CANCELED", Assert.Single(events, e => e.JobId == "was-pending").State);
    }

    [Fact]
    public async Task PrepareForRestart_PublishesQueuedCancellationAfterPersistenceOutsideEngineLock()
    {
        using var sandbox = new JobSandbox();
        var git = new BlockingGit();
        var config = sandbox.Config();
        using var snapshots = new SnapshotService(config, new LocalScanner(git));
        using var engine = new JobEngine(config, snapshots, git);
        var events = new ConcurrentQueue<(JobUpdatedEventDto Event, bool LockFree, bool Persisted)>();
        engine.EventSink = payload =>
        {
            var updated = Assert.IsType<JobUpdatedEventDto>(payload);
            if (updated.State is not ("INTERRUPTED" or "CANCELED")) return;
            var read = Task.Run(() => engine.GetJob(new GetJobParams(updated.JobId)).Ok);
            var lockFree = read.Wait(TimeSpan.FromSeconds(1)) && read.Result;
            var persisted = new JobStore(config).Load()
                .Any(job => job.Id == updated.JobId && job.State == updated.State);
            events.Enqueue((updated, lockFree, persisted));
        };
        var active = Assert.IsType<RunBatchResultDto>(engine.RunBatch(Batch()).Data);
        await git.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var queued = Assert.IsType<RunBatchResultDto>(engine.RunBatch(Batch()).Data);

        Assert.True(await engine.PrepareForRestartAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5)));

        Assert.Contains(events, entry => entry.Event.JobId == active.JobId && entry.Event.State == "INTERRUPTED");
        Assert.Contains(events, entry => entry.Event.JobId == queued.JobId && entry.Event.State == "CANCELED");
        Assert.All(events, entry =>
        {
            Assert.True(entry.LockFree);
            Assert.True(entry.Persisted);
        });
    }

    [Fact]
    public void Recovery_PublishesBufferedTransitionsWhenSubscriberAttachesLate()
    {
        using var sandbox = new JobSandbox();
        var config = sandbox.Config();
        SeedUnfinishedJobs(config);
        using var snapshots = new SnapshotService(config);
        using var engine = new JobEngine(config, snapshots);
        Assert.True(engine.GetJobs(new GetJobsParams()).Ok);
        var events = new List<JobUpdatedEventDto>();
        Action<object> sink = payload => events.Add(Assert.IsType<JobUpdatedEventDto>(payload));

        engine.EventSink = sink;
        engine.EventSink = sink;
        Assert.True(engine.GetJobs(new GetJobsParams()).Ok);

        Assert.Equal(2, events.Count);
        Assert.Contains(events, e => e.JobId == "was-running" && e.State == "INTERRUPTED");
        Assert.Contains(events, e => e.JobId == "was-pending" && e.State == "CANCELED");
        engine.Dispose();
        using var replacementSnapshots = new SnapshotService(config);
        using var replacement = new JobEngine(config, replacementSnapshots);
        replacement.EventSink = sink;
        Assert.True(replacement.GetJobs(new GetJobsParams()).Ok);
        Assert.Equal(2, events.Count);
    }

    [Fact]
    public async Task GracefulRestart_ReplaysUndeliveredTerminalNotificationsAfterReplacement()
    {
        using var sandbox = new JobSandbox();
        var config = sandbox.Config();
        var git = new BlockingGit();
        string activeId;
        string queuedId;
        using (var snapshots = new SnapshotService(config, new LocalScanner(git)))
        using (var engine = new JobEngine(config, snapshots, git))
        {
            activeId = Assert.IsType<RunBatchResultDto>(engine.RunBatch(Batch()).Data).JobId;
            await git.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            queuedId = Assert.IsType<RunBatchResultDto>(engine.RunBatch(Batch()).Data).JobId;
            Assert.True(await engine.PrepareForRestartAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5)));
        }

        var received = new List<JobUpdatedEventDto>();
        Action<object> sink = payload => received.Add(Assert.IsType<JobUpdatedEventDto>(payload));
        using (var snapshots = new SnapshotService(config))
        using (var engine = new JobEngine(config, snapshots))
        {
            engine.EventSink = sink;
            Assert.True(engine.GetJobs(new GetJobsParams()).Ok);
        }

        Assert.Equal(2, received.Count);
        Assert.Contains(received, entry => entry.JobId == activeId && entry.State == "INTERRUPTED");
        Assert.Contains(received, entry => entry.JobId == queuedId && entry.State == "CANCELED");
        using var finalSnapshots = new SnapshotService(config);
        using var finalEngine = new JobEngine(config, finalSnapshots);
        finalEngine.EventSink = sink;
        Assert.True(finalEngine.GetJobs(new GetJobsParams()).Ok);
        Assert.Equal(2, received.Count);
    }

    [Fact]
    public void Recovery_RetriesBufferedNotificationsAfterSubscriberFailure()
    {
        using var sandbox = new JobSandbox();
        var config = sandbox.Config();
        SeedUnfinishedJobs(config);
        using var snapshots = new SnapshotService(config);
        using var engine = new JobEngine(config, snapshots);
        engine.EventSink = _ => throw new InvalidOperationException("controlled subscriber failure");
        Assert.True(engine.GetJobs(new GetJobsParams()).Ok);
        var received = new List<JobUpdatedEventDto>();

        engine.EventSink = payload => received.Add(Assert.IsType<JobUpdatedEventDto>(payload));

        Assert.Equal(2, received.Count);
        Assert.Contains(received, entry => entry.JobId == "was-running");
        Assert.Contains(received, entry => entry.JobId == "was-pending");
    }

    [Fact]
    public void Recovery_NextQueryRetriesPendingNotificationsWithoutReattachingSubscriber()
    {
        using var sandbox = new JobSandbox();
        var config = sandbox.Config();
        SeedUnfinishedJobs(config);
        using var snapshots = new SnapshotService(config);
        using var engine = new JobEngine(config, snapshots);
        var failing = true;
        var received = new List<JobUpdatedEventDto>();
        engine.EventSink = payload =>
        {
            if (failing) throw new InvalidOperationException("controlled subscriber failure");
            received.Add(Assert.IsType<JobUpdatedEventDto>(payload));
        };
        Assert.True(engine.GetJobs(new GetJobsParams()).Ok);
        failing = false;

        Assert.True(engine.GetJobs(new GetJobsParams()).Ok);

        Assert.Equal(2, received.Count);
        Assert.Contains(received, entry => entry.JobId == "was-running");
        Assert.Contains(received, entry => entry.JobId == "was-pending");
    }

    [Fact]
    public void ReconcileAnnotation_FailedPersistenceBlocksAndRemainsRetryable()
    {
        using var sandbox = new JobSandbox();
        var config = sandbox.Config();
        SeedJob(config, "recovery", "DELETE", "FAILED", sandbox.Workspace, started: false);
        using var snapshots = new SnapshotService(config);
        using var engine = new JobEngine(config, snapshots);
        Assert.True(engine.GetJob(new GetJobParams("recovery")).Ok);
        var updates = new List<object>();
        engine.EventSink = updates.Add;
        Directory.Move(config.JobsRoot!, config.JobsRoot! + "-backup");
        File.WriteAllText(config.JobsRoot!, "fixture");

        Assert.Throws<IOException>(() => engine.AnnotateReconcile("recovery", "recovery:1", "UNKNOWN_APPLIED"));
        Assert.Empty(updates);
        Assert.Null(Assert.Single(Assert.IsType<JobDto>(engine.GetJob(new GetJobParams("recovery")).Data).Items).ErrorCode);

        File.Delete(config.JobsRoot!);
        Directory.Move(config.JobsRoot! + "-backup", config.JobsRoot!);
        engine.AnnotateReconcile("recovery", "recovery:1", "UNKNOWN_APPLIED");
        var saved = Assert.Single(new JobStore(config).Load());
        Assert.Equal(BridgeErrorCodes.ReconcileUnknown, Assert.Single(saved.Items).ErrorCode);
        Assert.Single(updates);
        Assert.Equal(BridgeErrorCodes.ConfirmRequired,
            engine.RetryFailed(new RetryFailedParams("recovery")).Error?.Code);
    }

    [Fact]
    public void Reconcile_FailedJobAnnotationMustFailStartupRecovery()
    {
        using var sandbox = new JobSandbox();
        var config = sandbox.Config();
        SeedJob(config, "recovery", "DELETE", "FAILED", sandbox.Workspace, started: false);
        var store = new JobStore(config);
        var journal = new OperationJournal(config);
        Assert.NotNull(journal.Begin("DELETE", "CF100A_Demo", "IMPL", null,
            Path.Combine(sandbox.Workspace, "CF100A_Demo_Impl"), "recovery", "recovery:1"));
        using var snapshots = new SnapshotService(config);
        using var engine = new JobEngine(config, snapshots);
        Assert.True(engine.GetJob(new GetJobParams("recovery")).Ok);
        var reconciler = new JournalReconciler(journal, new OperationAuditService(config),
            observer: result => engine.AnnotateReconcile(result.JobId, result.JobItemId, result.Status));
        using var held = new FileStream(store.FilePath, FileMode.Open, FileAccess.Read, FileShare.Read);

        Assert.Throws<IOException>(() => reconciler.Reconcile());
    }

    [Fact]
    public async Task ItemStart_IsDurableBeforeWriteAndCrashAfterJournalDoneRequiresConfirmation()
    {
        using var sandbox = new JobSandbox();
        var target = Path.Combine(sandbox.Workspace, "CF100A_Demo_Impl");
        var trash = Path.Combine(sandbox.Workspace, ".trash", "20260101000000", "CF100A_Demo_Impl");
        Directory.CreateDirectory(Path.GetDirectoryName(trash)!);
        Directory.Move(target, trash);
        Directory.Delete(Path.Combine(trash, ".git"), recursive: true);
        File.WriteAllText(Path.Combine(trash, "fixture.txt"), "restored");
        var config = sandbox.Config();
        var store = new JobStore(config);
        using var git = new HoldAfterRestoreGit(target, store.FilePath);
        using var snapshots = new SnapshotService(config);
        await snapshots.RefreshAsync(CancellationToken.None);
        using var engine = new JobEngine(config, snapshots, git);
        var atStart = new TaskCompletionSource<(StoredJobItem Item, bool TargetExists)>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var captureSync = new object();
        engine.EventSink = payload =>
        {
            if (payload is not JobUpdatedEventDto update
                || update.Current.Items.Count != 1
                || update.Current.Items[0].State != "RUNNING")
                return;
            lock (captureSync)
            {
                if (atStart.Task.IsCompleted) return;
                try
                {
                    var saved = store.Load().Single(job => job.Id == update.JobId);
                    atStart.TrySetResult((saved.Items.Single(), Directory.Exists(target)));
                }
                catch (Exception ex)
                {
                    atStart.TrySetException(ex);
                }
            }
        };
        var submitted = engine.RunBatch(MutationBatch("RESTORE", new { confirm = true }));
        Assert.True(submitted.Ok, submitted.Error?.Message);
        var id = Assert.IsType<RunBatchResultDto>(submitted.Data).JobId;
        using var held = await git.Locked.Task.WaitAsync(TimeSpan.FromSeconds(10));
        var completed = await WaitForJob(engine, id);
        Assert.Equal("INTERRUPTED", completed.State);
        Assert.Contains("保存失败", completed.Message, StringComparison.Ordinal);
        Assert.True(File.Exists(Path.Combine(target, "fixture.txt")));
        var journal = new OperationJournal(config).ReadAll().Where(entry => entry.JobId == id).ToList();
        Assert.NotEmpty(journal);
        Assert.Equal(OperationJournal.StatusDone, journal[^1].Status);

        var beforeWrite = await atStart.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.False(beforeWrite.TargetExists);
        Assert.Equal("RUNNING", beforeWrite.Item.State);
        Assert.False(string.IsNullOrWhiteSpace(beforeWrite.Item.StartedAt));
        var persisted = Assert.Single(Assert.Single(store.Load(), job => job.Id == id).Items);
        Assert.Equal("RUNNING", persisted.State);
        Assert.False(string.IsNullOrWhiteSpace(persisted.StartedAt));

        var crashJobs = Path.Combine(sandbox.DirectoryPath, "crash-jobs");
        Directory.CreateDirectory(crashJobs);
        File.Copy(store.FilePath, Path.Combine(crashJobs, JobStore.FileName));
        var replacementConfig = config with
        {
            JobsRoot = crashJobs,
            AuditRoot = Path.Combine(sandbox.DirectoryPath, "crash-audit"),
            JournalRoot = null
        };
        using var replacementSnapshots = new SnapshotService(replacementConfig);
        using var replacement = new JobEngine(replacementConfig, replacementSnapshots);
        var restored = Assert.IsType<JobDto>(replacement.GetJob(new GetJobParams(id)).Data);
        var restoredItem = Assert.Single(restored.Items);
        Assert.Equal("INTERRUPTED", restoredItem.State);
        Assert.False(string.IsNullOrWhiteSpace(restoredItem.StartedAt));
        Assert.Equal(BridgeErrorCodes.ConfirmRequired,
            replacement.RetryFailed(new RetryFailedParams(id)).Error?.Code);
    }

    [Fact]
    public async Task ItemStart_PersistenceFailurePreventsGitWriteAndReportsFailure()
    {
        using var sandbox = new JobSandbox();
        var repo = InitLocalRepo(sandbox, commit: true);
        var config = sandbox.Config();
        var store = new JobStore(config);
        var git = new TrackCreateWritesGit("persist-blocked");
        using var snapshots = new SnapshotService(config);
        await snapshots.RefreshAsync(CancellationToken.None);
        using var engine = new JobEngine(config, snapshots, git);
        var locked = new TaskCompletionSource<FileStream>(TaskCreationOptions.RunContinuationsAsynchronously);
        engine.EventSink = payload =>
        {
            if (payload is not JobUpdatedEventDto update
                || update.Current.State != "RUNNING"
                || update.Current.Items.Count != 1
                || update.Current.Items[0].State != "PENDING"
                || locked.Task.IsCompleted)
                return;
            try
            {
                var stream = new FileStream(store.FilePath, FileMode.Open, FileAccess.Read, FileShare.Read);
                if (!locked.TrySetResult(stream)) stream.Dispose();
            }
            catch (Exception ex)
            {
                locked.TrySetException(ex);
            }
        };
        var submitted = engine.RunBatch(MutationBatch("CREATE", new { branch = "persist-blocked", confirm = true }));
        Assert.True(submitted.Ok, submitted.Error?.Message);
        var id = Assert.IsType<RunBatchResultDto>(submitted.Data).JobId;
        using var held = await locked.Task.WaitAsync(TimeSpan.FromSeconds(10));
        var job = await WaitForJob(engine, id);

        Assert.Equal(0, git.WriteCalls);
        Assert.Equal("", TestGit.Capture(repo, "branch", "--list", "persist-blocked"));
        Assert.DoesNotContain(new OperationJournal(config).ReadAll(), entry => entry.JobId == id);
        Assert.Equal("INTERRUPTED", job.State);
        Assert.Contains("保存失败", job.Message, StringComparison.Ordinal);
        var item = Assert.Single(job.Items);
        Assert.Equal(BridgeErrorCodes.IoError, item.ErrorCode);
        Assert.Null(item.StartedAt);
        Assert.Contains("未执行", item.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task JournalCloseFailure_OldBatchJobMustRemainAvailableForRecoveryAfterHistoryPruning()
    {
        using var sandbox = new JobSandbox();
        var target = Path.Combine(sandbox.Workspace, "CF100A_Demo_Impl");
        var trash = Path.Combine(sandbox.Workspace, ".trash", "20260101000000", "CF100A_Demo_Impl");
        Directory.CreateDirectory(Path.GetDirectoryName(trash)!);
        Directory.Move(target, trash);
        Directory.Delete(Path.Combine(trash, ".git"), recursive: true);
        File.WriteAllText(Path.Combine(trash, "fixture.txt"), "restored");
        var config = sandbox.Config();
        var store = new JobStore(config);
        var journal = new OperationJournal(config);
        using var git = new HoldAfterRestoreGit(target, journal.FilePath);
        using var snapshots = new SnapshotService(config);
        await snapshots.RefreshAsync(CancellationToken.None);
        using var engine = new JobEngine(config, snapshots, git);
        var submitted = engine.RunBatch(MutationBatch("RESTORE", new { confirm = true }));
        Assert.True(submitted.Ok, submitted.Error?.Message);
        var id = Assert.IsType<RunBatchResultDto>(submitted.Data).JobId;
        using var held = await git.Locked.Task.WaitAsync(TimeSpan.FromSeconds(10));
        var completed = await WaitForJob(engine, id);
        Assert.True(File.Exists(Path.Combine(target, "fixture.txt")));
        Assert.Single(journal.ReadUnresolved(), entry => entry.JobId == id);
        held.Dispose();
        engine.Dispose();

        var original = Assert.Single(store.Load(), entry => entry.Id == id);
        var normalItems = original.Items.Select(item => item with
        {
            State = "OK",
            ErrorCode = null,
            Message = "ordinary completed job"
        }).ToArray();
        var newer = Enumerable.Range(0, 201).Select(index => original with
        {
            Id = "ordinary-" + index,
            State = "SUCCESS",
            Items = normalItems,
            PreserveOnRestart = false,
            RecoveryNotificationPending = false
        });
        Assert.True(store.TrySave(new[] { original }.Concat(newer).ToArray()));

        using var replacementSnapshots = new SnapshotService(config);
        using var replacement = new JobEngine(config, replacementSnapshots);
        var reconciler = new JournalReconciler(
            journal, new OperationAuditService(config),
            observer: recovery => replacement.AnnotateReconcile(recovery.JobId, recovery.JobItemId, recovery.Status));
        var recoveryFailure = Record.Exception(() => reconciler.Reconcile());
        var retryRecoveryFailure = Record.Exception(() => reconciler.Reconcile());
        Console.WriteLine($"CONTROLLED_BATCH_STATE={completed.State}; "
            + $"RECOVERY_FAILED={recoveryFailure is not null}; RETRY_FAILED={retryRecoveryFailure is not null}");
        Assert.Null(recoveryFailure);
        Assert.Null(retryRecoveryFailure);
        var restored = Assert.IsType<JobDto>(replacement.GetJob(new GetJobParams(id)).Data);
        Assert.NotEqual("SUCCESS", restored.State);
        Assert.Equal(BridgeErrorCodes.ReconcileUnknown, Assert.Single(restored.Items).ErrorCode);
        Assert.Equal(BridgeErrorCodes.ConfirmRequired,
            replacement.RetryFailed(new RetryFailedParams(id)).Error?.Code);
    }

    [Fact]
    public async Task JournalCloseFailure_BatchKnownFailureStillRequiresReconciliation()
    {
        using var sandbox = new JobSandbox();
        InitLocalRepo(sandbox, commit: true);
        var config = sandbox.Config();
        var journal = new OperationJournal(config);
        using var git = new HoldAfterFailedBranchGit(journal.FilePath, "controlled-failure");
        using var snapshots = new SnapshotService(config);
        await snapshots.RefreshAsync(CancellationToken.None);
        using var engine = new JobEngine(config, snapshots, git);
        var submitted = engine.RunBatch(MutationBatch("CREATE", new { confirm = true, branch = "controlled-failure" }));
        Assert.True(submitted.Ok, submitted.Error?.Message);
        var id = Assert.IsType<RunBatchResultDto>(submitted.Data).JobId;
        using var held = await git.Locked.Task.WaitAsync(TimeSpan.FromSeconds(10));
        var completed = await WaitForJob(engine, id);
        Assert.Single(journal.ReadUnresolved(), entry => entry.JobId == id);
        Assert.Equal(BridgeErrorCodes.ReconcileUnknown, Assert.Single(completed.Items).ErrorCode);
        Assert.Equal(BridgeErrorCodes.ConfirmRequired,
            engine.RetryFailed(new RetryFailedParams(id)).Error?.Code);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task JournalCloseFailure_SingleRepoActionReportsUnknownInsteadOfOrdinaryOutcome(bool successfulWrite)
    {
        using var sandbox = new JobSandbox();
        var repo = InitLocalRepo(sandbox, commit: true);
        File.WriteAllText(Path.Combine(repo, "to-commit.txt"), "fixture");
        TestGit.Run(repo, "add", "to-commit.txt");
        var before = TestGit.Capture(repo, "rev-parse", "HEAD");
        var config = sandbox.Config();
        var journal = new OperationJournal(config);
        using var git = new HoldAfterCommitGit(journal.FilePath, successfulWrite);
        var index = TestData.Index(sandbox.Workspace, new ComponentSpec("CF100A_Demo", new[]
        {
            new RepoSpec("IMPL", repo, State: "DIRTY", HeadSha: before)
        }));
        var args = JsonSerializer.SerializeToElement(new { confirm = true, message = "controlled commit" })
            .EnumerateObject().ToDictionary(entry => entry.Name, entry => entry.Value.Clone());
        var actions = new RepoActionService(config: config, git: git, journal: journal);

        var result = await actions.RunAsync(new RunRepoActionParams("CF100A_Demo", "IMPL", "COMMIT", args), index);
        using var held = await git.Locked.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Single(journal.ReadUnresolved());
        var after = TestGit.Capture(repo, "rev-parse", "HEAD");
        Assert.Equal(successfulWrite, before != after);
        Assert.False(result.Ok);
        Assert.Equal(BridgeErrorCodes.ReconcileUnknown, result.Error?.Code);
        Assert.Contains("人工核对", result.Error!.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task JournalCloseFailure_BatchSingleRepoActionKeepsUnknownOutcome()
    {
        using var sandbox = new JobSandbox();
        var repo = InitLocalRepo(sandbox, commit: true);
        File.WriteAllText(Path.Combine(repo, "to-commit.txt"), "fixture");
        TestGit.Run(repo, "add", "to-commit.txt");
        var before = TestGit.Capture(repo, "rev-parse", "HEAD");
        var branch = TestGit.Capture(repo, "branch", "--show-current");
        TestGit.Run(repo, "config", "remote.origin.url", repo);
        TestGit.Run(repo, "config", "remote.origin.fetch", "+refs/heads/*:refs/remotes/origin/*");
        TestGit.Run(repo, "update-ref", $"refs/remotes/origin/{branch}", before);
        TestGit.Run(repo, "config", $"branch.{branch}.remote", "origin");
        TestGit.Run(repo, "config", $"branch.{branch}.merge", $"refs/heads/{branch}");
        var config = sandbox.Config();
        var journal = new OperationJournal(config);
        using var git = new HoldAfterCommitGit(journal.FilePath, successfulWrite: true);
        using var snapshots = new SnapshotService(config);
        await snapshots.RefreshAsync(CancellationToken.None);
        var actions = new RepoActionService(config: config, git: git, journal: journal);
        using var engine = new JobEngine(config, snapshots, git, actions: actions, journal: journal);

        var submitted = engine.RunBatch(MutationBatch("COMMIT", new { confirm = true, message = "controlled commit" }));
        Assert.True(submitted.Ok, submitted.Error?.Message);
        var id = Assert.IsType<RunBatchResultDto>(submitted.Data).JobId;
        var completion = WaitForJob(engine, id);
        if (await Task.WhenAny(git.Locked.Task, completion) == completion)
        {
            var early = await completion;
            var item = Assert.Single(early.Items);
            Assert.Fail($"Commit did not reach the injected write: {early.State}, {item.State}, {item.ErrorCode}, {item.Message}");
        }
        using var held = await git.Locked.Task.WaitAsync(TimeSpan.FromSeconds(10));
        var completed = await completion;

        Assert.NotEqual(before, TestGit.Capture(repo, "rev-parse", "HEAD"));
        Assert.Single(journal.ReadUnresolved(), entry => entry.JobId == id);
        Assert.Equal("FAILED", completed.State);
        Assert.Equal(BridgeErrorCodes.ReconcileUnknown, Assert.Single(completed.Items).ErrorCode);
        Assert.Equal(BridgeErrorCodes.ConfirmRequired,
            engine.RetryFailed(new RetryFailedParams(id)).Error?.Code);
    }

    [Fact]
    public async Task JournalCloseFailure_CanceledBatchSingleRepoActionKeepsCanceledState()
    {
        using var sandbox = new JobSandbox();
        var repo = InitLocalRepo(sandbox, commit: true);
        File.WriteAllText(Path.Combine(repo, "to-commit.txt"), "fixture");
        TestGit.Run(repo, "add", "to-commit.txt");
        var before = TestGit.Capture(repo, "rev-parse", "HEAD");
        var branch = TestGit.Capture(repo, "branch", "--show-current");
        TestGit.Run(repo, "config", "remote.origin.url", repo);
        TestGit.Run(repo, "config", "remote.origin.fetch", "+refs/heads/*:refs/remotes/origin/*");
        TestGit.Run(repo, "update-ref", $"refs/remotes/origin/{branch}", before);
        TestGit.Run(repo, "config", $"branch.{branch}.remote", "origin");
        TestGit.Run(repo, "config", $"branch.{branch}.merge", $"refs/heads/{branch}");
        var config = sandbox.Config();
        var journal = new OperationJournal(config);
        using var git = new LoseAndLockCommitGit(journal.FilePath, "cancel");
        using var snapshots = new SnapshotService(config);
        await snapshots.RefreshAsync(CancellationToken.None);
        var actions = new RepoActionService(config: config, git: git, journal: journal);
        using var engine = new JobEngine(config, snapshots, git, actions: actions, journal: journal);
        var submitted = engine.RunBatch(MutationBatch("COMMIT", new { confirm = true, message = "controlled commit" }));
        Assert.True(submitted.Ok, submitted.Error?.Message);
        var id = Assert.IsType<RunBatchResultDto>(submitted.Data).JobId;
        using var held = await git.Locked.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.True(engine.CancelJob(new CancelJobParams(id)).Ok);
        var completed = await WaitForJob(engine, id);

        Assert.NotEqual(before, TestGit.Capture(repo, "rev-parse", "HEAD"));
        Assert.Single(journal.ReadUnresolved(), entry => entry.JobId == id);
        var item = Assert.Single(completed.Items);
        Assert.Equal("CANCELED", item.State);
        Assert.Null(item.ErrorCode);
        Assert.Contains("日志", item.Message!, StringComparison.Ordinal);
        Assert.Contains("人工核对", item.Message!, StringComparison.Ordinal);
        Assert.Equal(BridgeErrorCodes.ConfirmRequired,
            engine.RetryFailed(new RetryFailedParams(id)).Error?.Code);
    }

    [Theory]
    [InlineData("timeout")]
    [InlineData("exception")]
    public async Task JournalCloseFailure_SingleRepoLostResultRequiresExplicitReconciliation(string outcome)
    {
        using var sandbox = new JobSandbox();
        var repo = InitLocalRepo(sandbox, commit: true);
        File.WriteAllText(Path.Combine(repo, "to-commit.txt"), "fixture");
        TestGit.Run(repo, "add", "to-commit.txt");
        var before = TestGit.Capture(repo, "rev-parse", "HEAD");
        var config = sandbox.Config();
        var journal = new OperationJournal(config);
        using var git = new LoseAndLockCommitGit(journal.FilePath, outcome);
        var index = TestData.Index(sandbox.Workspace, new ComponentSpec("CF100A_Demo", new[]
        {
            new RepoSpec("IMPL", repo, State: "DIRTY", HeadSha: before)
        }));
        var args = JsonSerializer.SerializeToElement(new { confirm = true, message = "controlled commit" })
            .EnumerateObject().ToDictionary(entry => entry.Name, entry => entry.Value.Clone());
        var actions = new RepoActionService(config: config, git: git, journal: journal);

        var result = await actions.RunAsync(new RunRepoActionParams("CF100A_Demo", "IMPL", "COMMIT", args), index);
        using var held = await git.Locked.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.NotEqual(before, TestGit.Capture(repo, "rev-parse", "HEAD"));
        Assert.Single(journal.ReadUnresolved());
        Assert.False(result.Ok);
        Assert.Equal(BridgeErrorCodes.ReconcileUnknown, result.Error?.Code);
        Assert.Contains("日志", result.Error!.Message, StringComparison.Ordinal);
        Assert.Contains("人工核对", result.Error.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("timeout")]
    [InlineData("exception")]
    [InlineData("cancel")]
    [InlineData("success-after-cancel")]
    public async Task JournalCloseFailure_BatchLostResultRequiresExplicitReconciliation(string outcome)
    {
        using var sandbox = new JobSandbox();
        var repo = InitLocalRepo(sandbox, commit: true);
        var config = sandbox.Config();
        var journal = new OperationJournal(config);
        using var git = new LoseAndLockBranchGit(journal.FilePath, outcome);
        using var snapshots = new SnapshotService(config);
        await snapshots.RefreshAsync(CancellationToken.None);
        using var engine = new JobEngine(config, snapshots, git, journal: journal);
        var submitted = engine.RunBatch(MutationBatch("CREATE", new { branch = "locked-outcome", confirm = true }));
        Assert.True(submitted.Ok, submitted.Error?.Message);
        var id = Assert.IsType<RunBatchResultDto>(submitted.Data).JobId;
        using var held = await git.Locked.Task.WaitAsync(TimeSpan.FromSeconds(10));
        if (outcome is "cancel" or "success-after-cancel")
            Assert.True(engine.CancelJob(new CancelJobParams(id)).Ok);
        var job = await WaitForJob(engine, id);

        Assert.Equal("locked-outcome", TestGit.Capture(repo, "branch", "--list", "locked-outcome"));
        Assert.Single(journal.ReadUnresolved(), entry => entry.JobId == id);
        var item = Assert.Single(job.Items);
        if (outcome is "cancel" or "success-after-cancel")
        {
            Assert.Equal("CANCELED", item.State);
            Assert.Null(item.ErrorCode);
        }
        else
        {
            Assert.Equal("FAILED", item.State);
            Assert.Equal(BridgeErrorCodes.ReconcileUnknown, item.ErrorCode);
        }
        Assert.Contains("日志", item.Message!, StringComparison.Ordinal);
        Assert.Contains("人工核对", item.Message!, StringComparison.Ordinal);
        Assert.Equal(BridgeErrorCodes.ConfirmRequired,
            engine.RetryFailed(new RetryFailedParams(id)).Error?.Code);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task JournalCloseFailure_BackupRestoreReportsUnknown(bool successfulReset)
    {
        using var sandbox = new JobSandbox();
        var repo = InitLocalRepo(sandbox, commit: true);
        var target = TestGit.Capture(repo, "rev-parse", "HEAD");
        const string backupRef = "refs/backup/sync/20260101000000/IMPL";
        TestGit.Run(repo, "update-ref", backupRef, target);
        File.WriteAllText(Path.Combine(repo, "after.txt"), "later");
        TestGit.CommitAll(repo, "later");
        var before = TestGit.Capture(repo, "rev-parse", "HEAD");
        var config = sandbox.Config();
        var journal = new OperationJournal(config);
        using var git = new HoldAfterBackupWriteGit(journal.FilePath, successfulReset);
        var service = new BackupRefService(config, git, journal);

        var (result, error) = await service.RestoreAsync(repo, "IMPL", backupRef);
        using var held = await git.Locked.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Single(journal.ReadUnresolved());
        Assert.Equal(successfulReset ? target : before, TestGit.Capture(repo, "rev-parse", "HEAD"));
        Assert.Null(result);
        Assert.Equal(BridgeErrorCodes.ReconcileUnknown, error?.Code);
        Assert.Contains("人工核对", error!.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("timeout")]
    [InlineData("exception")]
    public async Task JournalCloseFailure_BackupRestoreLostResultRequiresExplicitReconciliation(string outcome)
    {
        using var sandbox = new JobSandbox();
        var repo = InitLocalRepo(sandbox, commit: true);
        var target = TestGit.Capture(repo, "rev-parse", "HEAD");
        const string backupRef = "refs/backup/sync/20260101000000/IMPL";
        TestGit.Run(repo, "update-ref", backupRef, target);
        File.WriteAllText(Path.Combine(repo, "after.txt"), "later");
        TestGit.CommitAll(repo, "later");
        var config = sandbox.Config();
        var journal = new OperationJournal(config);
        using var git = new LoseAndLockResetGit(journal.FilePath, outcome);
        var service = new BackupRefService(config, git, journal);

        var (result, error) = await service.RestoreAsync(repo, "IMPL", backupRef);
        using var held = await git.Locked.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(target, TestGit.Capture(repo, "rev-parse", "HEAD"));
        Assert.Single(journal.ReadUnresolved());
        Assert.Null(result);
        Assert.Equal(BridgeErrorCodes.ReconcileUnknown, error?.Code);
        Assert.Contains("日志", error!.Message, StringComparison.Ordinal);
        Assert.Contains("人工核对", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task BackupRestore_CancellationAfterResetNeverRecordsDone()
    {
        using var sandbox = new JobSandbox();
        var repo = InitLocalRepo(sandbox, commit: true);
        var target = TestGit.Capture(repo, "rev-parse", "HEAD");
        const string backupRef = "refs/backup/sync/20260101000000/IMPL";
        TestGit.Run(repo, "update-ref", backupRef, target);
        File.WriteAllText(Path.Combine(repo, "after.txt"), "later");
        TestGit.CommitAll(repo, "later");
        var config = sandbox.Config();
        var journal = new OperationJournal(config);
        using var cancellation = new CancellationTokenSource();
        var git = new CancelAfterResetGit(cancellation);
        var service = new BackupRefService(config, git, journal);

        await Assert.ThrowsAsync<OperationCanceledException>(
            () => service.RestoreAsync(repo, "IMPL", backupRef, cancellation.Token));

        Assert.Equal(target, TestGit.Capture(repo, "rev-parse", "HEAD"));
        var entries = journal.ReadAll();
        Assert.Equal(2, entries.Count);
        Assert.Equal(OperationJournal.StatusReconciled, entries[1].Status);
        Assert.Equal(JournalReconciler.UnknownApplied, entries[1].ReconcileStatus);
    }

    [Fact]
    public async Task JournalCloseFailure_RetentionCleanupReportsUnknownAfterDeletion()
    {
        using var sandbox = new JobSandbox();
        InitLocalRepo(sandbox, commit: true);
        var trash = Path.Combine(sandbox.Workspace, ".trash", "20200101000000", "old.txt");
        Directory.CreateDirectory(Path.GetDirectoryName(trash)!);
        File.WriteAllText(trash, "expired fixture");
        var config = sandbox.Config();
        var journal = new OperationJournal(config);
        using var git = new HoldDuringBackupCleanupGit(journal.FilePath);
        var audit = new OperationAuditService(config);
        var backup = new BackupRefService(config, git);
        var service = new RetentionService(config, audit, backup, journal);

        var exception = await Assert.ThrowsAsync<CommandException>(() => service.RunAsync());
        using var held = await git.Locked.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.False(File.Exists(trash));
        Assert.Single(journal.ReadUnresolved());
        Assert.Equal(BridgeErrorCodes.ReconcileUnknown, exception.Error.Code);
        Assert.Contains("人工核对", exception.Error.Message, StringComparison.Ordinal);
        using var entry = JsonDocument.Parse(Assert.Single(File.ReadAllLines(audit.FilePath)));
        Assert.False(entry.RootElement.GetProperty("ok").GetBoolean());
        Assert.Equal(BridgeErrorCodes.ReconcileUnknown, entry.RootElement.GetProperty("errorCode").GetString());
        Assert.Equal(JournalReconciler.UnknownApplied, entry.RootElement.GetProperty("result").GetString());
    }

    [Fact]
    public async Task RetentionCleanup_CancellationAfterDeletionNeverRecordsDone()
    {
        using var sandbox = new JobSandbox();
        InitLocalRepo(sandbox, commit: true);
        var trash = Path.Combine(sandbox.Workspace, ".trash", "20200101000000", "old.txt");
        Directory.CreateDirectory(Path.GetDirectoryName(trash)!);
        File.WriteAllText(trash, "expired fixture");
        var config = sandbox.Config();
        var journal = new OperationJournal(config);
        using var cancellation = new CancellationTokenSource();
        var git = new CancelDuringBackupCleanupGit(cancellation);
        var service = new RetentionService(config, new OperationAuditService(config),
            new BackupRefService(config, git), journal);

        await Assert.ThrowsAsync<OperationCanceledException>(
            () => service.RunAsync(cancellationToken: cancellation.Token));

        Assert.False(File.Exists(trash));
        var entries = journal.ReadAll();
        Assert.Equal(2, entries.Count);
        Assert.Equal(OperationJournal.StatusReconciled, entries[1].Status);
        Assert.Equal(JournalReconciler.UnknownApplied, entries[1].ReconcileStatus);
    }

    [Fact]
    public async Task LegacyOrphanedJournal_RepeatedStartupBlocksWritesAndRetainsUnknown()
    {
        using var sandbox = new JobSandbox();
        var config = sandbox.Config();
        var journal = new OperationJournal(config);
        Assert.NotNull(journal.Begin("DELETE", "CF100A_Demo", "IMPL", null,
            jobId: "missing-job", jobItemId: "missing-job:1"));

        for (var attempt = 0; attempt < 2; attempt++)
        {
            using var snapshots = new SnapshotService(config);
            using var router = new HostCommandRouter(config, snapshots);
            var failure = await Assert.ThrowsAsync<IOException>(() => router.StartupReconcile);
            Assert.Contains("人工核对", failure.Message, StringComparison.Ordinal);
            var result = await router.DispatchAsync("bindComponent",
                JsonSerializer.SerializeToElement(new { componentId = "CF100A_Demo" }), CancellationToken.None);
            Assert.False(result.Ok);
            Assert.Equal(BridgeErrorCodes.Internal, result.Error!.Code);
            Assert.Contains("恢复失败", result.Error.Message, StringComparison.Ordinal);
        }

        var records = journal.ReadAll();
        Assert.Single(records, record => record.Status == OperationJournal.StatusStarted);
        Assert.Equal(OperationJournal.StatusReconciled, records[^1].Status);
        Assert.Equal(JournalReconciler.UnknownApplied, records[^1].ReconcileStatus);
        Assert.True(records[^1].AuditRecorded);
    }

    [Fact]
    public async Task TerminalPersistenceFailure_MustNotPublishOrdinarySuccess()
    {
        using var sandbox = new JobSandbox();
        var repo = InitLocalRepo(sandbox, commit: true);
        var config = sandbox.Config();
        var journal = new OperationJournal(config);
        var store = new JobStore(config);
        using var git = new HoldAfterBranchStoreGit(store.FilePath);
        using var snapshots = new SnapshotService(config);
        await snapshots.RefreshAsync(CancellationToken.None);
        var finished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var events = new ConcurrentQueue<JobUpdatedEventDto>();
        using var engine = new JobEngine(config, snapshots, git, journal: journal,
            onJobFinished: () => finished.TrySetResult());
        engine.EventSink = payload =>
        {
            if (payload is JobUpdatedEventDto update) events.Enqueue(update);
        };
        var submitted = engine.RunBatch(MutationBatch("CREATE", new { branch = "store-lock", confirm = true }));
        Assert.True(submitted.Ok, submitted.Error?.Message);
        var id = Assert.IsType<RunBatchResultDto>(submitted.Data).JobId;
        using var held = await git.Locked.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await finished.Task.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal("store-lock", TestGit.Capture(repo, "branch", "--list", "store-lock"));
        Assert.Equal(OperationJournal.StatusDone, journal.ReadAll().Last(entry => entry.JobId == id).Status);
        var saved = Assert.Single(store.Load(), entry => entry.Id == id);
        Assert.Equal("RUNNING", saved.State);
        Assert.Equal("RUNNING", Assert.Single(saved.Items!).State);
        var visible = Assert.IsType<JobDto>(engine.GetJob(new GetJobParams(id)).Data);
        Assert.Equal("INTERRUPTED", visible.State);
        Assert.Contains("保存", visible.Message, StringComparison.Ordinal);
        Assert.Equal("INTERRUPTED", Assert.Single(visible.Items).State);
        Assert.DoesNotContain(events, payload => payload.JobId == id
            && payload.Current.Items.Any(item => item.State == "OK"));
        held.Dispose();

        using var restartedSnapshots = new SnapshotService(config);
        using var restarted = new JobEngine(config, restartedSnapshots, journal: journal);
        var recovered = await WaitForJob(restarted, id);
        Assert.Equal("INTERRUPTED", recovered.State);
        Assert.Equal("INTERRUPTED", Assert.Single(recovered.Items).State);
        Assert.Equal(BridgeErrorCodes.ConfirmRequired,
            restarted.RetryFailed(new RetryFailedParams(id)).Error?.Code);

        Assert.DoesNotContain(events, payload => payload.JobId == id && payload.State == "SUCCESS");
    }

    [Fact]
    public async Task TerminalPersistenceFailure_StopsRemainingWritesEvenIfStorageRecovers()
    {
        using var sandbox = new JobSandbox();
        InitLocalRepo(sandbox, commit: true);
        var secondRepo = Path.Combine(sandbox.Workspace, "CF100B_Other_Impl");
        TestGit.InitRepo(secondRepo);
        File.WriteAllText(Path.Combine(secondRepo, "tracked.txt"), "fixture");
        TestGit.CommitAll(secondRepo, "fixture");
        TestGit.Run(secondRepo, "remote", "add", "origin",
            Path.Combine(sandbox.DirectoryPath, "local-origin", "CF100B_Other_Impl"));
        var config = sandbox.Config();
        var store = new JobStore(config);
        using var git = new HoldAfterBranchStoreGit(store.FilePath);
        using var snapshots = new SnapshotService(config);
        await snapshots.RefreshAsync(CancellationToken.None);
        var finished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var engine = new JobEngine(config, snapshots, git, journal: new OperationJournal(config),
            onJobFinished: () => finished.TrySetResult());
        engine.EventSink = payload =>
        {
            if (payload is JobUpdatedEventDto update && update.State == "RUNNING"
                && update.Current.Items.Any(item => item.State == "INTERRUPTED")
                && git.Locked.Task.IsCompletedSuccessfully)
                git.Locked.Task.Result.Dispose();
        };
        var args = MutationBatch("CREATE", new { branch = "store-lock", confirm = true })
            with { ComponentIds = new[] { "CF100A_Demo", "CF100B_Other" } };
        var submitted = engine.RunBatch(args);
        Assert.True(submitted.Ok, submitted.Error?.Message);
        var id = Assert.IsType<RunBatchResultDto>(submitted.Data).JobId;
        await git.Locked.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await finished.Task.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal(string.Empty, TestGit.Capture(secondRepo, "branch", "--list", "store-lock"));
        var job = Assert.IsType<JobDto>(engine.GetJob(new GetJobParams(id)).Data);
        Assert.Equal("INTERRUPTED", job.State);
        Assert.Equal("CANCELED", job.Items[1].State);
    }

    [Fact]
    public async Task TerminalPersistenceFailure_AfterItemSaveStillReportsUnpersistedJob()
    {
        using var sandbox = new JobSandbox();
        InitLocalRepo(sandbox, commit: true);
        var config = sandbox.Config();
        var store = new JobStore(config);
        using var snapshots = new SnapshotService(config);
        await snapshots.RefreshAsync(CancellationToken.None);
        var locked = new TaskCompletionSource<FileStream>(TaskCreationOptions.RunContinuationsAsynchronously);
        var finished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var events = new ConcurrentQueue<JobUpdatedEventDto>();
        using var engine = new JobEngine(config, snapshots, journal: new OperationJournal(config),
            onJobFinished: () => finished.TrySetResult());
        engine.EventSink = payload =>
        {
            if (payload is not JobUpdatedEventDto update) return;
            events.Enqueue(update);
            if (update.State != "RUNNING" || !update.Current.Items.Any(item => item.State == "OK")
                || locked.Task.IsCompleted) return;
            try
            {
                locked.TrySetResult(new FileStream(store.FilePath, FileMode.Open, FileAccess.Read, FileShare.Read));
            }
            catch (Exception ex)
            {
                locked.TrySetException(ex);
                throw;
            }
        };
        var submitted = engine.RunBatch(MutationBatch("CREATE", new { branch = "terminal-lock", confirm = true }));
        Assert.True(submitted.Ok, submitted.Error?.Message);
        var id = Assert.IsType<RunBatchResultDto>(submitted.Data).JobId;
        using var held = await locked.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await finished.Task.WaitAsync(TimeSpan.FromSeconds(10));

        var saved = Assert.Single(store.Load(), entry => entry.Id == id);
        Assert.Equal("RUNNING", saved.State);
        Assert.Equal("OK", Assert.Single(saved.Items!).State);
        var visible = Assert.IsType<JobDto>(engine.GetJob(new GetJobParams(id)).Data);
        Assert.Equal("INTERRUPTED", visible.State);
        Assert.Contains("保存", visible.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(events, payload => payload.JobId == id && payload.State == "SUCCESS");
    }

    [Fact]
    public async Task BatchCreate_JournalWriteFailureDoesNotCreateBranchOrBaselineRef()
    {
        using var sandbox = new JobSandbox();
        var repo = InitLocalRepo(sandbox, commit: true);
        var config = BrokenJournalConfig(sandbox);
        using var snapshots = new SnapshotService(config);
        await snapshots.RefreshAsync(CancellationToken.None);
        using var engine = new JobEngine(config, snapshots);

        var job = await RunAndWait(engine, MutationBatch("CREATE", new { branch = "blocked-journal", confirm = true }));

        Assert.Equal("", TestGit.Capture(repo, "branch", "--list", "blocked-journal"));
        Assert.Equal("", TestGit.Capture(repo, "for-each-ref", "--format=%(refname)", "refs/baseline/create"));
        Assert.Equal("FAILED", job.State);
        var item = Assert.Single(job.Items);
        Assert.Equal(BridgeErrorCodes.IoError, item.ErrorCode);
        Assert.Contains("未执行", item.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task BatchDelete_JournalWriteFailureDoesNotMoveTheRepository()
    {
        using var sandbox = new JobSandbox();
        var repo = InitLocalRepo(sandbox, commit: false);
        var config = BrokenJournalConfig(sandbox);
        using var snapshots = new SnapshotService(config);
        await snapshots.RefreshAsync(CancellationToken.None);
        using var engine = new JobEngine(config, snapshots);

        var job = await RunAndWait(engine,
            MutationBatch("DELETE", new { confirm = true, confirmText = "CF100A_Demo" }));

        Assert.True(Directory.Exists(repo));
        Assert.False(Directory.Exists(Path.Combine(sandbox.Workspace, ".trash")));
        Assert.Equal("FAILED", job.State);
        Assert.Equal(BridgeErrorCodes.IoError, Assert.Single(job.Items).ErrorCode);
    }

    [Fact]
    public async Task BatchUndo_JournalWriteFailureDoesNotDeleteTheCreatedBranch()
    {
        using var sandbox = new JobSandbox();
        var repo = InitLocalRepo(sandbox, commit: true);
        TestGit.Run(repo, "branch", "blocked-undo", "HEAD");
        TestGit.Run(repo, "update-ref", "refs/baseline/create/fixture/IMPL", "HEAD");
        var config = BrokenJournalConfig(sandbox);
        var now = DateTime.UtcNow.ToString("O");
        new JobStore(config).Save(new[]
        {
            new StoredJob("undo-source", "CREATE", "SUCCESS", now, now, now, new[]
            {
                new StoredJobItem("CF100A_Demo", "IMPL", "CF100A_Demo_Impl", "OK", now, now,
                    null, null, null, null, null, BaselineRef: "refs/baseline/create/fixture/IMPL")
            }, new StoredJobArguments("blocked-undo", null, null, true, false, false, false, false, false, null),
                "tester", "fixture", SourceWorkspaceRoot: sandbox.Workspace)
        });
        using var snapshots = new SnapshotService(config);
        await snapshots.RefreshAsync(CancellationToken.None);
        using var engine = new JobEngine(config, snapshots);

        var accepted = Assert.IsType<RunBatchResultDto>(engine.RunCreateUndo("undo-source").Data);
        var job = await WaitForJob(engine, accepted.JobId);

        Assert.Equal("blocked-undo", TestGit.Capture(repo, "branch", "--list", "blocked-undo"));
        Assert.Equal("FAILED", job.State);
        Assert.Equal(BridgeErrorCodes.IoError, Assert.Single(job.Items).ErrorCode);
    }

    [Theory]
    [InlineData("timeout")]
    [InlineData("exception")]
    [InlineData("cancel")]
    [InlineData("success-after-cancel")]
    public async Task BatchCreate_WriteThenLostResultIsJournaledUnknown(string outcome)
    {
        using var sandbox = new JobSandbox();
        var repo = InitLocalRepo(sandbox, commit: true);
        var config = sandbox.Config();
        var git = new LostWriteOutcomeGit(outcome);
        using var snapshots = new SnapshotService(config);
        await snapshots.RefreshAsync(CancellationToken.None);
        using var engine = new JobEngine(config, snapshots, git);
        var submitted = engine.RunBatch(MutationBatch("CREATE", new { branch = "lost-outcome", confirm = true }));
        Assert.True(submitted.Ok, submitted.Error?.Message);
        var id = Assert.IsType<RunBatchResultDto>(submitted.Data).JobId;
        if (outcome is "cancel" or "success-after-cancel")
        {
            await git.Written.Task.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.True(engine.CancelJob(new CancelJobParams(id)).Ok);
        }
        var job = await WaitForJob(engine, id);

        Assert.Equal("lost-outcome", TestGit.Capture(repo, "branch", "--list", "lost-outcome"));
        var entries = new OperationJournal(config).ReadAll().Where(entry => entry.JobId == id).ToList();
        Assert.Equal(2, entries.Count);
        Assert.Equal(OperationJournal.StatusStarted, entries[0].Status);
        Assert.Equal(OperationJournal.StatusReconciled, entries[1].Status);
        Assert.Equal("UNKNOWN_APPLIED", entries[1].ReconcileStatus);
        Assert.Equal(BridgeErrorCodes.ReconcileUnknown, entries[1].ErrorCode);
        var item = Assert.Single(job.Items);
        Assert.NotNull(item.StartedAt);
        if (outcome is "cancel" or "success-after-cancel")
        {
            Assert.Equal("CANCELED", item.State);
            Assert.Null(item.ErrorCode);
        }
        else
        {
            Assert.Equal("FAILED", item.State);
            Assert.Equal(outcome == "timeout" ? BridgeErrorCodes.Timeout : BridgeErrorCodes.Internal, item.ErrorCode);
        }
        Assert.Equal(BridgeErrorCodes.ConfirmRequired, engine.RetryFailed(new RetryFailedParams(id)).Error?.Code);
    }

    [Fact]
    public async Task BatchCreate_DeterministicWriteFailureRemainsJournaledFailed()
    {
        using var sandbox = new JobSandbox();
        var repo = InitLocalRepo(sandbox, commit: true);
        var config = sandbox.Config();
        using var snapshots = new SnapshotService(config);
        await snapshots.RefreshAsync(CancellationToken.None);
        using var engine = new JobEngine(config, snapshots, new LostWriteOutcomeGit("definite-failure"));

        var job = await RunAndWait(engine, MutationBatch("CREATE", new { branch = "lost-outcome", confirm = true }));

        Assert.Equal("", TestGit.Capture(repo, "branch", "--list", "lost-outcome"));
        var entries = new OperationJournal(config).ReadAll().Where(entry => entry.JobId == job.Id).ToList();
        Assert.Equal(2, entries.Count);
        Assert.Equal(OperationJournal.StatusStarted, entries[0].Status);
        Assert.Equal(OperationJournal.StatusFailed, entries[1].Status);
        Assert.Equal(BridgeErrorCodes.GitFailed, entries[1].ErrorCode);
    }

    [Fact]
    public async Task BatchCreate_WithoutJournalRetainsExistingBehaviorAndDryRunDoesNotWrite()
    {
        using var sandbox = new JobSandbox();
        var repo = InitLocalRepo(sandbox, commit: true);
        var config = sandbox.Config() with { JournalRoot = null };
        using var snapshots = new SnapshotService(config);
        await snapshots.RefreshAsync(CancellationToken.None);
        using var engine = new JobEngine(config, snapshots);

        var preview = await RunAndWait(engine,
            MutationBatch("CREATE", new { branch = "preview-only", dryRun = true }));
        Assert.Equal("PREVIEW", preview.State);
        Assert.Equal("", TestGit.Capture(repo, "branch", "--list", "preview-only"));
        var created = await RunAndWait(engine,
            MutationBatch("CREATE", new { branch = "allowed-local", confirm = true }));
        Assert.Equal("SUCCESS", created.State);
        Assert.Equal("allowed-local", TestGit.Capture(repo, "branch", "--list", "allowed-local"));
    }

    [Fact]
    public async Task BatchDelete_WithoutJournalMovesTheEligibleLocalRepository()
    {
        using var sandbox = new JobSandbox();
        var repo = InitLocalRepo(sandbox, commit: false);
        var config = sandbox.Config() with { JournalRoot = null };
        using var snapshots = new SnapshotService(config);
        await snapshots.RefreshAsync(CancellationToken.None);
        using var engine = new JobEngine(config, snapshots);

        var job = await RunAndWait(engine,
            MutationBatch("DELETE", new { confirm = true, confirmText = "CF100A_Demo" }));

        var item = Assert.Single(job.Items);
        Assert.True(item.State == "OK", item.Message);
        Assert.False(Directory.Exists(repo));
    }

    [Fact]
    public void GetJobs_DoesNotDeleteExpiredTrash()
    {
        using var sandbox = new JobSandbox();
        var oldTrash = Path.Combine(sandbox.Workspace, ".trash", "20200101000000", "keep.txt");
        Directory.CreateDirectory(Path.GetDirectoryName(oldTrash)!);
        File.WriteAllText(oldTrash, "fixture");
        var config = sandbox.Config();
        using var snapshots = new SnapshotService(config);
        using var engine = new JobEngine(config, snapshots);

        Assert.True(engine.GetJobs(new GetJobsParams()).Ok);

        Assert.True(File.Exists(oldTrash));
    }

    [Fact]
    public void GetJobs_PagesWithoutRepeatingItemsAndReportsTheNextOffset()
    {
        using var sandbox = new JobSandbox();
        var config = sandbox.Config();
        var now = DateTime.UtcNow.ToString("O");
        var jobs = Enumerable.Range(0, 150).Select(index => StoredFixture("job-" + index, "SUCCESS", "OK", now)).ToList();
        new JobStore(config).Save(jobs);
        using var snapshots = new SnapshotService(config);
        using var engine = new JobEngine(config, snapshots);

        var first = Assert.IsType<JobsDto>(engine.GetJobs(Page(80, 0)).Data);
        var second = Assert.IsType<JobsDto>(engine.GetJobs(Page(80, 80)).Data);
        Assert.Equal("job-149", first.Jobs[0].Id);
        Assert.Equal("job-69", second.Jobs[0].Id);
        Assert.Equal(70, second.Jobs.Count);
        Assert.Empty(first.Jobs.Select(job => job.Id).Intersect(second.Jobs.Select(job => job.Id)));
        var json = JsonSerializer.SerializeToElement(first, new JsonSerializerOptions(JsonSerializerDefaults.Web));
        Assert.Equal(150, json.GetProperty("total").GetInt32());
        Assert.Equal(80, json.GetProperty("nextOffset").GetInt32());
        var finalJson = JsonSerializer.SerializeToElement(second, new JsonSerializerOptions(JsonSerializerDefaults.Web));
        Assert.Equal(JsonValueKind.Null, finalJson.GetProperty("nextOffset").ValueKind);
        Assert.Equal(BridgeErrorCodes.InvalidArgument, engine.GetJobs(Page(80, -1)).Error?.Code);
    }

    [Fact]
    public async Task GetJobs_SegmentsPageMixedHistoryAndReportAllActiveJobs()
    {
        using var sandbox = new JobSandbox();
        var git = new BlockingGit();
        var config = sandbox.Config();
        using var snapshots = new SnapshotService(config, new LocalScanner(git));
        using var engine = new JobEngine(config, snapshots, git);
        var activeIds = new HashSet<string>
        {
            Assert.IsType<RunBatchResultDto>(engine.RunBatch(Batch()).Data).JobId
        };
        await git.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        for (var index = 0; index < 200; index++)
            activeIds.Add(Assert.IsType<RunBatchResultDto>(engine.RunBatch(Batch()).Data).JobId);
        for (var index = 0; index < 35; index++)
        {
            var historyId = Assert.IsType<RunBatchResultDto>(engine.RunBatch(Batch()).Data).JobId;
            Assert.True(engine.CancelJob(new CancelJobParams(historyId)).Ok);
        }

        var activeFirst = Assert.IsType<JobsDto>(engine.GetJobs(Page(100, 0, "active")).Data);
        var activeSecond = Assert.IsType<JobsDto>(engine.GetJobs(Page(100, 100, "active")).Data);
        var activeThird = Assert.IsType<JobsDto>(engine.GetJobs(Page(100, 200, "active")).Data);
        var activeJobs = activeFirst.Jobs.Concat(activeSecond.Jobs).Concat(activeThird.Jobs).ToList();
        Assert.True(activeJobs.All(job => job.State is "PENDING" or "RUNNING"),
            "Active pages must not contain completed jobs.");
        Assert.Equal(201, activeJobs.Select(job => job.Id).Distinct().Count());
        Assert.True(activeIds.SetEquals(activeJobs.Select(job => job.Id)));
        Assert.Single(activeThird.Jobs);

        var historyFirst = Assert.IsType<JobsDto>(engine.GetJobs(Page(20, 0, "history")).Data);
        var historySecond = Assert.IsType<JobsDto>(engine.GetJobs(Page(20, 20, "history")).Data);
        Assert.Equal(20, historyFirst.Jobs.Count);
        Assert.Equal(15, historySecond.Jobs.Count);
        Assert.All(historyFirst.Jobs.Concat(historySecond.Jobs), job => Assert.Equal("CANCELED", job.State));
        Assert.Empty(historyFirst.Jobs.Select(job => job.Id).Intersect(historySecond.Jobs.Select(job => job.Id)));

        var defaultPage = Assert.IsType<JobsDto>(engine.GetJobs(Page(20, 0)).Data);
        Assert.All(defaultPage.Jobs, job => Assert.Equal("CANCELED", job.State));
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        var activeJson = JsonSerializer.SerializeToElement(activeFirst, options);
        var historyJson = JsonSerializer.SerializeToElement(historyFirst, options);
        var defaultJson = JsonSerializer.SerializeToElement(defaultPage, options);
        Assert.Equal(201, activeJson.GetProperty("total").GetInt32());
        Assert.Equal(35, historyJson.GetProperty("total").GetInt32());
        Assert.Equal(236, defaultJson.GetProperty("total").GetInt32());
        foreach (var json in new[] { activeJson, historyJson, defaultJson })
        {
            Assert.Equal(201, json.GetProperty("activeTotal").GetInt32());
            Assert.Equal(35, json.GetProperty("historyTotal").GetInt32());
        }
        Assert.Equal(BridgeErrorCodes.InvalidArgument, engine.GetJobs(Page(20, 0, "unknown")).Error?.Code);
    }

    [Fact]
    public void JobStore_LimitsOnlyOrdinaryHistoryAndKeepsLegacyRestartOutcomes()
    {
        using var sandbox = new JobSandbox();
        var config = sandbox.Config();
        var now = DateTime.UtcNow.ToString("O");
        var interrupted = StoredFixture("legacy-restart", "CANCELED", "CANCELED", now) with
        {
            Items = new[]
            {
                new StoredJobItem("CF100A_Demo", "IMPL", null, "CANCELED",
                    null, now, null, "进程重启：未开始执行", null, null, null)
            }
        };
        var inconsistent = StoredFixture("unfinished-item", "SUCCESS", "RUNNING", now);
        var ordinary = Enumerable.Range(0, 205)
            .Select(index => StoredFixture("normal-" + index, "SUCCESS", "OK", now));
        var store = new JobStore(config);
        store.Save(new[] { interrupted, inconsistent }.Concat(ordinary).ToList());

        var saved = store.Load();

        Assert.Equal(202, saved.Count);
        Assert.Contains(saved, job => job.Id == "legacy-restart");
        Assert.Contains(saved, job => job.Id == "unfinished-item");
        Assert.DoesNotContain(saved, job => job.Id == "normal-4");
        Assert.Contains(saved, job => job.Id == "normal-5");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task UnknownOutcomes_SurviveTrimmingRecoveryAndRestartWithConfirmation(bool legacyFile)
    {
        using var sandbox = new JobSandbox();
        var config = sandbox.Config();
        var store = new JobStore(config);
        var now = DateTime.UtcNow.ToString("O");
        var uncertain = Enumerable.Range(0, 210).Select(index =>
        {
            var variant = index % 7;
            var state = variant == 1 ? "CANCELED" : variant == 4 ? "PARTIAL" : "FAILED";
            var itemState = variant switch { 1 => "CANCELED", 4 => "INTERRUPTED", 6 => "", _ => "FAILED" };
            var error = variant switch
            {
                0 => BridgeErrorCodes.ReconcileUnknown,
                2 => BridgeErrorCodes.Timeout,
                3 => BridgeErrorCodes.Internal,
                _ => null
            };
            var message = variant == 5
                ? "journal reconcile: NOT_APPLIED（写前 HEAD 未变化，可安全重试）"
                : null;
            var startedAt = variant is 1 or 2 or 3 ? now : null;
            return StoredFixture("uncertain-" + index, state, itemState, now) with
            {
                Kind = "DELETE",
                SourceWorkspaceRoot = sandbox.Workspace,
                Items = new[]
                {
                    new StoredJobItem("CF100A_Demo", "IMPL", "CF100A_Demo_Impl", itemState,
                        startedAt, now, error, message, null, null, null)
                }
            };
        }).ToList();
        var interrupted = StoredFixture("unfinished-recovery", "RUNNING", "RUNNING", now) with
        {
            SourceWorkspaceRoot = sandbox.Workspace
        };
        var ordinary = Enumerable.Range(0, 205)
            .Select(index => StoredFixture("normal-" + index, "SUCCESS", "OK", now));
        var jobs = uncertain.Concat(new[] { interrupted }).Concat(ordinary).ToList();
        if (legacyFile)
        {
            Directory.CreateDirectory(store.DirectoryPath);
            File.WriteAllText(store.FilePath, JsonSerializer.Serialize(new { version = 1, jobs },
                new JsonSerializerOptions(JsonSerializerDefaults.Web)));
        }
        else
        {
            Assert.True(store.TrySave(jobs));
        }

        Assert.Equal(411, store.Load().Count);
        var git = new BlockingGit();
        using var snapshots = new SnapshotService(config, new LocalScanner(git));
        using var engine = new JobEngine(config, snapshots, git);
        Assert.Equal("INTERRUPTED",
            Assert.IsType<JobDto>(engine.GetJob(new GetJobParams("unfinished-recovery")).Data).State);
        Assert.True(await engine.PrepareForRestartAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5)));
        engine.Dispose();

        using var replacementSnapshots = new SnapshotService(config, new LocalScanner(git));
        using var replacement = new JobEngine(config, replacementSnapshots, git);
        var first = Assert.IsType<JobsDto>(replacement.GetJobs(Page(200, 0, "history")).Data);
        var second = Assert.IsType<JobsDto>(replacement.GetJobs(Page(200, 200, "history")).Data);
        var third = Assert.IsType<JobsDto>(replacement.GetJobs(Page(200, 400, "history")).Data);
        var restored = first.Jobs.Concat(second.Jobs).Concat(third.Jobs).ToList();
        Assert.Equal(411, first.Total);
        Assert.Equal(411, first.HistoryTotal);
        Assert.Equal(0, first.ActiveTotal);
        Assert.Equal(200, first.NextOffset);
        Assert.Equal(400, second.NextOffset);
        Assert.Null(third.NextOffset);
        Assert.Equal(411, restored.Select(job => job.Id).Distinct().Count());
        Assert.All(uncertain, job => Assert.Contains(restored, entry => entry.Id == job.Id));
        Assert.Contains(restored, job => job.Id == "unfinished-recovery");
        Assert.DoesNotContain(restored, job => job.Id == "normal-4");
        Assert.Contains(restored, job => job.Id == "normal-5");
        Assert.Null(Assert.Single(Assert.Single(restored, job => job.Id == "uncertain-1").Items).ErrorCode);

        foreach (var job in uncertain.Append(interrupted))
        {
            var retry = replacement.RetryFailed(new RetryFailedParams(job.Id));
            Assert.True(!retry.Ok && retry.Error?.Code == BridgeErrorCodes.ConfirmRequired,
                $"Expected manual confirmation for {job.Id}; received {retry.Error?.Code ?? "success"}.");
        }
        Assert.Equal(0, git.Calls);
    }

    [Fact]
    public void JobStore_StillLimitsDefiniteFailuresAndUnstartedCancellations()
    {
        using var sandbox = new JobSandbox();
        var config = sandbox.Config();
        var now = DateTime.UtcNow.ToString("O");
        var ordinary = Enumerable.Range(0, 204).Select(index =>
        {
            var canceled = index % 2 == 0;
            var state = canceled ? "CANCELED" : "FAILED";
            return StoredFixture("ordinary-" + index, state, state, now) with
            {
                Items = new[]
                {
                    new StoredJobItem("CF100A_Demo", "IMPL", null, state,
                        canceled ? null : now, now, canceled ? null : BridgeErrorCodes.GitFailed,
                        null, null, null, null)
                }
            };
        }).ToList();
        var store = new JobStore(config);

        Assert.True(store.TrySave(ordinary));
        var saved = store.Load();

        Assert.Equal(200, saved.Count);
        Assert.DoesNotContain(saved, job => job.Id == "ordinary-3");
        Assert.Contains(saved, job => job.Id == "ordinary-4");
    }

    [Theory]
    [InlineData(JournalReconciler.UnknownApplied)]
    [InlineData(JournalReconciler.NotApplied)]
    public async Task ReconcileAnnotation_PersistsAnOlderInMemoryJobAfterHistoryTrimming(string status)
    {
        using var sandbox = new JobSandbox();
        var config = sandbox.Config();
        var store = new JobStore(config);
        var now = DateTime.UtcNow.ToString("O");
        var target = StoredFixture("recover-old", "FAILED", "FAILED", now) with
        {
            Kind = "FETCH", // No backup semantics: still eligible for ordinary history pruning.
            SourceWorkspaceRoot = sandbox.Workspace,
            Items = new[]
            {
                new StoredJobItem("CF100A_Demo", "IMPL", "CF100A_Demo_Impl", "FAILED",
                    null, now, null, null, null, null, null)
            }
        };
        var ordinary = Enumerable.Range(0, 199)
            .Select(index => StoredFixture("normal-" + index, "SUCCESS", "OK", now));
        Assert.True(store.TrySave(new[] { target }.Concat(ordinary).ToList()));

        var git = new BlockingGit();
        using var snapshots = new SnapshotService(config, new LocalScanner(git));
        using var engine = new JobEngine(config, snapshots, git);
        engine.EventSink = _ => { };
        Assert.True(engine.GetJob(new GetJobParams(target.Id)).Ok);
        Assert.True(engine.RunBatch(Batch()).Ok);
        await git.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var queued = Assert.IsType<RunBatchResultDto>(engine.RunBatch(Batch()).Data);
        Assert.Equal("CANCELED",
            Assert.IsType<CancelJobResultDto>(engine.CancelJob(new CancelJobParams(queued.JobId)).Data).State);
        var trimmed = store.Load();
        Assert.False(Assert.Single(trimmed, job => job.Id == queued.JobId).RecoveryNotificationPending);
        Assert.DoesNotContain(trimmed, job => job.Id == target.Id);

        engine.AnnotateReconcile(target.Id, target.Id + ":1", status);

        var saved = Assert.Single(store.Load(), job => job.Id == target.Id);
        Assert.Contains(status, Assert.Single(saved.Items).Message, StringComparison.Ordinal);
        Assert.True(await engine.PrepareForRestartAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5)));
        engine.Dispose();

        using var replacementSnapshots = new SnapshotService(config, new LocalScanner(git));
        using var replacement = new JobEngine(config, replacementSnapshots, git);
        var first = Assert.IsType<JobsDto>(replacement.GetJobs(Page(200, 0, "history")).Data);
        var second = Assert.IsType<JobsDto>(replacement.GetJobs(Page(200, 200, "history")).Data);
        Assert.Contains(first.Jobs.Concat(second.Jobs), job => job.Id == target.Id);
        if (status == JournalReconciler.UnknownApplied)
            Assert.Equal(BridgeErrorCodes.ConfirmRequired,
                replacement.RetryFailed(new RetryFailedParams(target.Id)).Error?.Code);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ReconcileAnnotation_MissingLinkedJobOrItemFailsClosed(bool missingJob)
    {
        using var sandbox = new JobSandbox();
        var config = sandbox.Config();
        var store = new JobStore(config);
        var now = DateTime.UtcNow.ToString("O");
        var target = StoredFixture("recover-old", "FAILED", "FAILED", now) with
        {
            SourceWorkspaceRoot = sandbox.Workspace
        };
        var ordinary = Enumerable.Range(0, missingJob ? 200 : 0)
            .Select(index => StoredFixture("normal-" + index, "SUCCESS", "OK", now));
        Assert.True(store.TrySave(new[] { target }.Concat(ordinary).ToList()));
        using var snapshots = new SnapshotService(config);
        using var engine = new JobEngine(config, snapshots);
        var itemId = missingJob ? target.Id + ":1" : target.Id + ":missing";

        Assert.Throws<IOException>(() => engine.AnnotateReconcile(target.Id, itemId, JournalReconciler.UnknownApplied));
        engine.AnnotateReconcile(null, null, JournalReconciler.UnknownApplied);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ReconcileAnnotation_CanceledItemHasNoErrorCodeButStillRequiresConfirmation(bool started)
    {
        using var sandbox = new JobSandbox();
        var config = sandbox.Config();
        SeedJob(config, "canceled-recovery", "DELETE", "CANCELED", sandbox.Workspace, started: started);
        using (var snapshots = new SnapshotService(config))
        using (var engine = new JobEngine(config, snapshots))
        {
            engine.AnnotateReconcile("canceled-recovery", "canceled-recovery:1", JournalReconciler.UnknownApplied);
            var item = Assert.Single(Assert.IsType<JobDto>(
                engine.GetJob(new GetJobParams("canceled-recovery")).Data).Items);
            Assert.Null(item.ErrorCode);
            Assert.Contains("UNKNOWN_APPLIED", item.Message, StringComparison.Ordinal);
            Assert.Equal(BridgeErrorCodes.ConfirmRequired,
                engine.RetryFailed(new RetryFailedParams("canceled-recovery")).Error?.Code);
        }

        using var replacementSnapshots = new SnapshotService(config);
        using var replacement = new JobEngine(config, replacementSnapshots);
        var restored = Assert.Single(Assert.IsType<JobDto>(
            replacement.GetJob(new GetJobParams("canceled-recovery")).Data).Items);
        Assert.Null(restored.ErrorCode);
        Assert.Equal(BridgeErrorCodes.ConfirmRequired,
            replacement.RetryFailed(new RetryFailedParams("canceled-recovery")).Error?.Code);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Recovery_LegacyCanceledUnknownHasNoErrorCodeAndRequiresConfirmation(bool legacyNote)
    {
        using var sandbox = new JobSandbox();
        var config = sandbox.Config();
        var now = DateTime.UtcNow.ToString("O");
        var target = StoredFixture("legacy-canceled", "CANCELED", "CANCELED", now) with
        {
            Kind = "DELETE",
            SourceWorkspaceRoot = sandbox.Workspace,
            Items = new[]
            {
                new StoredJobItem("CF100A_Demo", "IMPL", "CF100A_Demo_Impl", "CANCELED",
                    null, now, legacyNote ? null : BridgeErrorCodes.ReconcileUnknown,
                    legacyNote ? "journal reconcile: NOT_APPLIED（写前 HEAD 未变化，可安全重试）" : null,
                    null, null, null)
            }
        };
        var ordinary = Enumerable.Range(0, 201)
            .Select(index => StoredFixture("normal-" + index, "SUCCESS", "OK", now));
        Assert.True(new JobStore(config).TrySave(new[] { target }.Concat(ordinary).ToList()));

        using (var snapshots = new SnapshotService(config))
        using (var engine = new JobEngine(config, snapshots))
        {
            var item = Assert.Single(Assert.IsType<JobDto>(
                engine.GetJob(new GetJobParams(target.Id)).Data).Items);
            Assert.Null(item.ErrorCode);
            Assert.Contains("UNKNOWN_APPLIED", item.Message, StringComparison.Ordinal);
            Assert.Equal(BridgeErrorCodes.ConfirmRequired,
                engine.RetryFailed(new RetryFailedParams(target.Id)).Error?.Code);
        }

        using var replacementSnapshots = new SnapshotService(config);
        using var replacement = new JobEngine(config, replacementSnapshots);
        var restored = Assert.Single(Assert.IsType<JobDto>(
            replacement.GetJob(new GetJobParams(target.Id)).Data).Items);
        Assert.Null(restored.ErrorCode);
        Assert.Equal(BridgeErrorCodes.ConfirmRequired,
            replacement.RetryFailed(new RetryFailedParams(target.Id)).Error?.Code);
    }

    [Fact]
    public void ReconcileAnnotation_CanceledUnknownRemainsGuardedIfDisplayMessageChanges()
    {
        using var sandbox = new JobSandbox();
        var config = sandbox.Config();
        SeedJob(config, "canceled-recovery", "DELETE", "CANCELED", sandbox.Workspace, started: false);
        using (var snapshots = new SnapshotService(config))
        using (var engine = new JobEngine(config, snapshots))
            engine.AnnotateReconcile("canceled-recovery", "canceled-recovery:1", JournalReconciler.UnknownApplied);

        var store = new JobStore(config);
        var file = JsonNode.Parse(File.ReadAllText(store.FilePath))!.AsObject();
        file["jobs"]![0]!["items"]![0]!["message"] = "显示文案已更新";
        File.WriteAllText(store.FilePath, file.ToJsonString());

        var git = new BlockingGit();
        using var replacementSnapshots = new SnapshotService(config, new LocalScanner(git));
        using var replacement = new JobEngine(config, replacementSnapshots, git);
        var item = Assert.Single(Assert.IsType<JobDto>(
            replacement.GetJob(new GetJobParams("canceled-recovery")).Data).Items);
        Assert.Null(item.ErrorCode);
        var retry = replacement.RetryFailed(new RetryFailedParams("canceled-recovery"));

        Assert.Equal(BridgeErrorCodes.ConfirmRequired, retry.Error?.Code);
        Assert.False(git.Entered.Task.IsCompleted);
    }

    [Fact]
    public void Recovery_CanceledUnknownMessageRemainsGuardedAfterMessageChanges()
    {
        using var sandbox = new JobSandbox();
        var config = sandbox.Config();
        var now = DateTime.UtcNow.ToString("O");
        var target = StoredFixture("message-only", "CANCELED", "CANCELED", now) with
        {
            Kind = "DELETE",
            SourceWorkspaceRoot = sandbox.Workspace,
            Items = new[]
            {
                new StoredJobItem("CF100A_Demo", "IMPL", "CF100A_Demo_Impl", "CANCELED",
                    null, now, null, "journal reconcile: UNKNOWN_APPLIED（操作结果未知，请先人工核对再重试）",
                    null, null, null)
            }
        };
        var ordinary = Enumerable.Range(0, 201)
            .Select(index => StoredFixture("normal-" + index, "SUCCESS", "OK", now));
        var store = new JobStore(config);
        Assert.True(store.TrySave(new[] { target }.Concat(ordinary).ToList()));
        using (var snapshots = new SnapshotService(config))
        using (var engine = new JobEngine(config, snapshots))
        {
            Assert.True(engine.GetJob(new GetJobParams(target.Id)).Ok);
            Assert.Equal(BridgeErrorCodes.ConfirmRequired,
                engine.RetryFailed(new RetryFailedParams(target.Id)).Error?.Code);
        }

        var file = JsonNode.Parse(File.ReadAllText(store.FilePath))!.AsObject();
        file["jobs"]![0]!["items"]![0]!["message"] = "显示文案已更新";
        File.WriteAllText(store.FilePath, file.ToJsonString());

        var git = new BlockingGit();
        using var replacementSnapshots = new SnapshotService(config, new LocalScanner(git));
        using var replacement = new JobEngine(config, replacementSnapshots, git);
        var retry = replacement.RetryFailed(new RetryFailedParams(target.Id));

        Assert.Equal(BridgeErrorCodes.ConfirmRequired, retry.Error?.Code);
        Assert.False(git.Entered.Task.IsCompleted);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ReconcileAnnotation_MigratedUnknownMustBeDurableBeforeReturning(bool locked)
    {
        using var sandbox = new JobSandbox();
        var config = sandbox.Config();
        var now = DateTime.UtcNow.ToString("O");
        var target = StoredFixture("migrated", "CANCELED", "CANCELED", now) with
        {
            Kind = "DELETE",
            SourceWorkspaceRoot = sandbox.Workspace,
            PreserveOnRestart = true,
            Items = new[]
            {
                new StoredJobItem("CF100A_Demo", "IMPL", "CF100A_Demo_Impl", "CANCELED",
                    null, now, null, "journal reconcile: UNKNOWN_APPLIED（操作结果未知，请先人工核对再重试）",
                    null, null, null)
            }
        };
        var store = new JobStore(config);
        Assert.True(store.TrySave(new[] { target }));
        using var snapshots = new SnapshotService(config);
        using var engine = new JobEngine(config, snapshots);
        if (locked)
        {
            using var held = new FileStream(store.FilePath, FileMode.Open, FileAccess.Read, FileShare.Read);
            Assert.Throws<IOException>(() =>
                engine.AnnotateReconcile(target.Id, target.Id + ":1", JournalReconciler.UnknownApplied));
        }
        else
        {
            engine.AnnotateReconcile(target.Id, target.Id + ":1", JournalReconciler.UnknownApplied);
            Assert.Equal(BridgeErrorCodes.ReconcileUnknown, Assert.Single(Assert.Single(store.Load()).Items).ErrorCode);
        }
    }

    [Fact]
    public async Task JobStore_RetriesTransientFileLockWithoutLosingTheExistingFile()
    {
        using var sandbox = new JobSandbox();
        var store = new JobStore(sandbox.Config());
        var now = DateTime.UtcNow.ToString("O");
        Assert.True(store.TrySave(new[] { StoredFixture("before", "PENDING", "PENDING", now) }));
        using var held = new FileStream(store.FilePath, FileMode.Open, FileAccess.Read, FileShare.Read);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var save = Task.Run(() =>
        {
            started.TrySetResult();
            return store.TrySave(new[] { StoredFixture("after", "PENDING", "PENDING", now) });
        });
        await started.Task;
        await Task.Delay(75);
        held.Dispose();

        Assert.True(await save.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Equal("after", Assert.Single(store.Load()).Id);
    }

    private static StoredJob StoredFixture(string id, string state, string itemState, string now) =>
        new(id, "FETCH", state, now, now, now, new[]
        {
            new StoredJobItem("CF100A_Demo", "IMPL", null, itemState, now, now, null, null, null, null, null)
        }, new StoredJobArguments(null, null, null, false, false, false, false, false, false, null),
            "tester", "fixture");

    private static void SeedUnfinishedJobs(AppConfig config)
    {
        var now = DateTime.UtcNow.ToString("O");
        new JobStore(config).Save(new[]
        {
            StoredFixture("was-running", "RUNNING", "RUNNING", now),
            StoredFixture("was-pending", "PENDING", "PENDING", now),
            StoredFixture("already-finished", "SUCCESS", "OK", now)
        });
    }

    private static AppConfig BrokenJournalConfig(JobSandbox sandbox)
    {
        var notDirectory = Path.Combine(sandbox.DirectoryPath, "journal-is-a-file");
        File.WriteAllText(notDirectory, "fixture");
        return sandbox.Config() with { JournalRoot = notDirectory };
    }

    private static string InitLocalRepo(JobSandbox sandbox, bool commit)
    {
        var repo = Path.Combine(sandbox.Workspace, "CF100A_Demo_Impl");
        TestGit.InitRepo(repo);
        TestGit.Run(repo, "remote", "add", "origin",
            Path.Combine(sandbox.DirectoryPath, "local-origin", "CF100A_Demo_Impl"));
        if (commit)
        {
            File.WriteAllText(Path.Combine(repo, "tracked.txt"), "fixture");
            TestGit.CommitAll(repo, "fixture");
        }
        return repo;
    }

    private static RunBatchParams MutationBatch(string kind, object arguments)
    {
        var args = JsonSerializer.SerializeToElement(arguments).EnumerateObject()
            .ToDictionary(entry => entry.Name, entry => entry.Value.Clone());
        return new RunBatchParams(kind, new[] { "CF100A_Demo" }, new[] { "IMPL" }, args);
    }

    private static async Task<JobDto> RunAndWait(JobEngine engine, RunBatchParams parameters)
    {
        var result = engine.RunBatch(parameters);
        Assert.True(result.Ok, result.Error?.Message);
        return await WaitForJob(engine, Assert.IsType<RunBatchResultDto>(result.Data).JobId);
    }

    private static async Task<JobDto> WaitForJob(JobEngine engine, string id)
    {
        var stopwatch = Stopwatch.StartNew();
        while (stopwatch.Elapsed < TimeSpan.FromSeconds(15))
        {
            var job = Assert.IsType<JobDto>(engine.GetJob(new GetJobParams(id)).Data);
            if (job.State is not ("PENDING" or "RUNNING")) return job;
            await Task.Delay(25);
        }
        throw new TimeoutException("The controlled local job did not finish.");
    }

    private static GetJobsParams Page(int limit, int offset, string? segment = null) =>
        JsonSerializer.Deserialize<GetJobsParams>(JsonSerializer.Serialize(new { limit, offset, segment }),
            new JsonSerializerOptions(JsonSerializerDefaults.Web))!;

    private static void SeedJob(AppConfig config, string id, string kind, string state, string? sourceWorkspace,
        string? errorCode = null, bool started = true)
    {
        var now = DateTime.UtcNow.ToString("O");
        var itemState = state == "SUCCESS" ? "OK" : state;
        var store = new JobStore(config);
        store.Save(new[]
        {
            new StoredJob(id, kind, state, now, now, now, new[]
            {
                new StoredJobItem("CF100A_Demo", "IMPL", "CF100A_Demo_Impl", itemState,
                    started ? now : null, now, errorCode, null, null, null, null,
                    ExpectHead: "fixture-head", BaselineRef: "refs/heads/base")
            }, new StoredJobArguments("topic", null, null, true, false, false, false, false, false, null),
                "tester", "fixture")
        });
        if (sourceWorkspace is not null)
        {
            var file = JsonNode.Parse(File.ReadAllText(store.FilePath))!.AsObject();
            file["jobs"]![0]!["sourceWorkspaceRoot"] = sourceWorkspace;
            File.WriteAllText(store.FilePath, file.ToJsonString());
        }
    }

    private static RunBatchParams Batch() =>
        new("FETCH", new[] { "CF100A_Demo" }, new[] { "IMPL" });

    private static Task<bool> Prepare(JobEngine engine)
    {
        var method = typeof(JobEngine).GetMethod("PrepareForRestartAsync", BindingFlags.Public | BindingFlags.Instance);
        Assert.NotNull(method);
        return Assert.IsAssignableFrom<Task<bool>>(method!.Invoke(engine, new object[] { CancellationToken.None }));
    }

    private sealed class BlockingGit : GitCli
    {
        private int _calls;
        public int Calls => Volatile.Read(ref _calls);
        public bool CancellationObserved { get; private set; }
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override async Task<GitResult> RunAsync(string workingDirectory, IReadOnlyList<string> arguments,
            CancellationToken cancellationToken = default, TimeSpan? timeout = null,
            IReadOnlyDictionary<string, string>? extraEnvironment = null)
        {
            Interlocked.Increment(ref _calls);
            Entered.TrySetResult();
            try
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            }
            catch (OperationCanceledException)
            {
                CancellationObserved = true;
                return GitResult.Cancelled();
            }
            throw new InvalidOperationException("The controlled Git operation unexpectedly completed.");
        }
    }

    private sealed class DelayedCancellationGit : GitCli
    {
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override async Task<GitResult> RunAsync(string workingDirectory, IReadOnlyList<string> arguments,
            CancellationToken cancellationToken = default, TimeSpan? timeout = null,
            IReadOnlyDictionary<string, string>? extraEnvironment = null)
        {
            Entered.TrySetResult();
            await Release.Task;
            return GitResult.Cancelled();
        }
    }

    private sealed class HoldAfterRestoreGit(string restoredPath, string fileToLock) : GitCli, IDisposable
    {
        private FileStream? _held;
        public TaskCompletionSource<FileStream> Locked { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override Task<GitResult> RunAsync(string workingDirectory, IReadOnlyList<string> arguments,
            CancellationToken cancellationToken = default, TimeSpan? timeout = null,
            IReadOnlyDictionary<string, string>? extraEnvironment = null)
        {
            if (string.Equals(workingDirectory, restoredPath, StringComparison.OrdinalIgnoreCase)
                && arguments.Count == 2 && arguments[0] == "rev-parse" && arguments[1] == "HEAD"
                && Directory.Exists(restoredPath))
            {
                try
                {
                    _held = new FileStream(fileToLock, FileMode.Open, FileAccess.Read, FileShare.Read);
                    Locked.TrySetResult(_held);
                    return Task.FromResult(new GitResult(0, "fixture-head", string.Empty));
                }
                catch (Exception ex)
                {
                    Locked.TrySetException(ex);
                    throw;
                }
            }
            return Task.FromResult(GitResult.Fail("unexpected controlled Git command"));
        }

        public void Dispose() => _held?.Dispose();
    }

    private sealed class HoldAfterCommitGit(string journalFile, bool successfulWrite) : GitCli, IDisposable
    {
        private FileStream? _held;
        public TaskCompletionSource<FileStream> Locked { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override async Task<GitResult> RunAsync(string workingDirectory, IReadOnlyList<string> arguments,
            CancellationToken cancellationToken = default, TimeSpan? timeout = null,
            IReadOnlyDictionary<string, string>? extraEnvironment = null)
        {
            if (arguments.Count > 0 && arguments[0] == "commit")
            {
                var result = successfulWrite
                    ? await base.RunAsync(workingDirectory, arguments, cancellationToken, timeout, extraEnvironment)
                    : GitResult.Fail("controlled commit failure");
                try
                {
                    _held = new FileStream(journalFile, FileMode.Open, FileAccess.Read, FileShare.Read);
                    Locked.TrySetResult(_held);
                }
                catch (Exception ex)
                {
                    Locked.TrySetException(ex);
                    throw;
                }
                return result;
            }
            return await base.RunAsync(workingDirectory, arguments, cancellationToken, timeout, extraEnvironment);
        }

        public void Dispose() => _held?.Dispose();
    }

    private sealed class HoldAfterFailedBranchGit(string journalFile, string branch) : GitCli, IDisposable
    {
        private FileStream? _held;
        public TaskCompletionSource<FileStream> Locked { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override Task<GitResult> RunAsync(string workingDirectory, IReadOnlyList<string> arguments,
            CancellationToken cancellationToken = default, TimeSpan? timeout = null,
            IReadOnlyDictionary<string, string>? extraEnvironment = null)
        {
            if (arguments.Count == 3 && arguments[0] == "branch" && arguments[1] == branch)
            {
                try
                {
                    _held = new FileStream(journalFile, FileMode.Open, FileAccess.Read, FileShare.Read);
                    Locked.TrySetResult(_held);
                    return Task.FromResult(GitResult.Fail("controlled branch failure"));
                }
                catch (Exception ex)
                {
                    Locked.TrySetException(ex);
                    throw;
                }
            }
            return base.RunAsync(workingDirectory, arguments, cancellationToken, timeout, extraEnvironment);
        }

        public void Dispose() => _held?.Dispose();
    }

    private sealed class HoldAfterBackupWriteGit(string journalFile, bool successfulReset) : GitCli, IDisposable
    {
        private FileStream? _held;
        public TaskCompletionSource<FileStream> Locked { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override async Task<GitResult> RunAsync(string workingDirectory, IReadOnlyList<string> arguments,
            CancellationToken cancellationToken = default, TimeSpan? timeout = null,
            IReadOnlyDictionary<string, string>? extraEnvironment = null)
        {
            var isReset = arguments.Count > 0 && arguments[0] == "reset";
            var isSafetyRef = arguments.Count > 1 && arguments[0] == "update-ref"
                && arguments[1].StartsWith(BackupRefService.RestoreRefPrefix, StringComparison.Ordinal);
            if ((successfulReset && isReset) || (!successfulReset && isSafetyRef))
            {
                var result = successfulReset
                    ? await base.RunAsync(workingDirectory, arguments, cancellationToken, timeout, extraEnvironment)
                    : GitResult.Fail("controlled safety ref failure");
                try
                {
                    _held = new FileStream(journalFile, FileMode.Open, FileAccess.Read, FileShare.Read);
                    Locked.TrySetResult(_held);
                }
                catch (Exception ex)
                {
                    Locked.TrySetException(ex);
                    throw;
                }
                return result;
            }
            return await base.RunAsync(workingDirectory, arguments, cancellationToken, timeout, extraEnvironment);
        }

        public void Dispose() => _held?.Dispose();
    }

    private sealed class HoldDuringBackupCleanupGit(string journalFile) : GitCli, IDisposable
    {
        private FileStream? _held;
        public TaskCompletionSource<FileStream> Locked { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override Task<GitResult> RunAsync(string workingDirectory, IReadOnlyList<string> arguments,
            CancellationToken cancellationToken = default, TimeSpan? timeout = null,
            IReadOnlyDictionary<string, string>? extraEnvironment = null)
        {
            if (arguments.Count > 0 && arguments[0] == "for-each-ref"
                && arguments.Contains(BackupRefService.SyncRefPrefix))
            {
                try
                {
                    _held = new FileStream(journalFile, FileMode.Open, FileAccess.Read, FileShare.Read);
                    Locked.TrySetResult(_held);
                }
                catch (Exception ex)
                {
                    Locked.TrySetException(ex);
                    throw;
                }
            }
            return base.RunAsync(workingDirectory, arguments, cancellationToken, timeout, extraEnvironment);
        }

        public void Dispose() => _held?.Dispose();
    }

    private sealed class LoseAndLockBranchGit(string journalFile, string outcome) : GitCli, IDisposable
    {
        private FileStream? _held;
        public TaskCompletionSource<FileStream> Locked { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override async Task<GitResult> RunAsync(string workingDirectory, IReadOnlyList<string> arguments,
            CancellationToken cancellationToken = default, TimeSpan? timeout = null,
            IReadOnlyDictionary<string, string>? extraEnvironment = null)
        {
            var result = await base.RunAsync(workingDirectory, arguments, cancellationToken, timeout, extraEnvironment);
            if (arguments.Count != 3 || arguments[0] != "branch" || arguments[1] != "locked-outcome"
                || !result.Success)
                return result;
            try
            {
                _held = new FileStream(journalFile, FileMode.Open, FileAccess.Read, FileShare.Read);
                Locked.TrySetResult(_held);
            }
            catch (Exception ex)
            {
                Locked.TrySetException(ex);
                throw;
            }
            if (outcome == "timeout") return GitResult.Timeout();
            if (outcome == "exception") throw new InvalidOperationException("controlled lost result");
            try { await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken); }
            catch (OperationCanceledException) when (outcome == "success-after-cancel") { return result; }
            throw new InvalidOperationException("The controlled write unexpectedly completed.");
        }

        public void Dispose() => _held?.Dispose();
    }

    private sealed class LoseAndLockCommitGit(string journalFile, string outcome) : GitCli, IDisposable
    {
        private FileStream? _held;
        public TaskCompletionSource<FileStream> Locked { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override async Task<GitResult> RunAsync(string workingDirectory, IReadOnlyList<string> arguments,
            CancellationToken cancellationToken = default, TimeSpan? timeout = null,
            IReadOnlyDictionary<string, string>? extraEnvironment = null)
        {
            var result = await base.RunAsync(workingDirectory, arguments, cancellationToken, timeout, extraEnvironment);
            if (arguments.Count == 0 || arguments[0] != "commit" || !result.Success) return result;
            try
            {
                _held = new FileStream(journalFile, FileMode.Open, FileAccess.Read, FileShare.Read);
                Locked.TrySetResult(_held);
            }
            catch (Exception ex)
            {
                Locked.TrySetException(ex);
                throw;
            }
            if (outcome == "timeout") return GitResult.Timeout();
            if (outcome == "cancel")
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            throw new InvalidOperationException("controlled lost result");
        }

        public void Dispose() => _held?.Dispose();
    }

    private sealed class LoseAndLockResetGit(string journalFile, string outcome) : GitCli, IDisposable
    {
        private FileStream? _held;
        public TaskCompletionSource<FileStream> Locked { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override async Task<GitResult> RunAsync(string workingDirectory, IReadOnlyList<string> arguments,
            CancellationToken cancellationToken = default, TimeSpan? timeout = null,
            IReadOnlyDictionary<string, string>? extraEnvironment = null)
        {
            var result = await base.RunAsync(workingDirectory, arguments, cancellationToken, timeout, extraEnvironment);
            if (arguments.Count == 0 || arguments[0] != "reset" || !result.Success) return result;
            try
            {
                _held = new FileStream(journalFile, FileMode.Open, FileAccess.Read, FileShare.Read);
                Locked.TrySetResult(_held);
            }
            catch (Exception ex)
            {
                Locked.TrySetException(ex);
                throw;
            }
            if (outcome == "timeout") return GitResult.Timeout();
            throw new InvalidOperationException("controlled lost result");
        }

        public void Dispose() => _held?.Dispose();
    }

    private sealed class HoldAfterBranchStoreGit(string storeFile) : GitCli, IDisposable
    {
        private FileStream? _held;
        public TaskCompletionSource<FileStream> Locked { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override async Task<GitResult> RunAsync(string workingDirectory, IReadOnlyList<string> arguments,
            CancellationToken cancellationToken = default, TimeSpan? timeout = null,
            IReadOnlyDictionary<string, string>? extraEnvironment = null)
        {
            var result = await base.RunAsync(workingDirectory, arguments, cancellationToken, timeout, extraEnvironment);
            if (arguments.Count != 3 || arguments[0] != "branch" || arguments[1] != "store-lock"
                || !result.Success || Locked.Task.IsCompleted) return result;
            try
            {
                _held = new FileStream(storeFile, FileMode.Open, FileAccess.Read, FileShare.Read);
                Locked.TrySetResult(_held);
            }
            catch (Exception ex)
            {
                Locked.TrySetException(ex);
                throw;
            }
            return result;
        }

        public void Dispose() => _held?.Dispose();
    }

    private sealed class CancelAfterResetGit(CancellationTokenSource cancellation) : GitCli
    {
        public override async Task<GitResult> RunAsync(string workingDirectory, IReadOnlyList<string> arguments,
            CancellationToken cancellationToken = default, TimeSpan? timeout = null,
            IReadOnlyDictionary<string, string>? extraEnvironment = null)
        {
            var token = cancellation.IsCancellationRequested ? CancellationToken.None : cancellationToken;
            var result = await base.RunAsync(workingDirectory, arguments, token, timeout, extraEnvironment);
            if (arguments.Count > 0 && arguments[0] == "reset" && result.Success) cancellation.Cancel();
            return result;
        }
    }

    private sealed class CancelDuringBackupCleanupGit(CancellationTokenSource cancellation) : GitCli
    {
        public override async Task<GitResult> RunAsync(string workingDirectory, IReadOnlyList<string> arguments,
            CancellationToken cancellationToken = default, TimeSpan? timeout = null,
            IReadOnlyDictionary<string, string>? extraEnvironment = null)
        {
            var result = await base.RunAsync(workingDirectory, arguments, cancellationToken, timeout, extraEnvironment);
            if (arguments.Count > 0 && arguments[0] == "for-each-ref"
                && arguments.Contains(BackupRefService.SyncRefPrefix))
                cancellation.Cancel();
            return result;
        }
    }

    private sealed class TrackCreateWritesGit(string branch) : GitCli
    {
        private int _writeCalls;
        public int WriteCalls => Volatile.Read(ref _writeCalls);

        public override Task<GitResult> RunAsync(string workingDirectory, IReadOnlyList<string> arguments,
            CancellationToken cancellationToken = default, TimeSpan? timeout = null,
            IReadOnlyDictionary<string, string>? extraEnvironment = null)
        {
            if ((arguments.Count == 3 && arguments[0] == "branch" && arguments[1] == branch)
                || (arguments.Count > 0 && arguments[0] == "update-ref"))
            {
                Interlocked.Increment(ref _writeCalls);
                return Task.FromResult(GitResult.Fail("controlled write must not run"));
            }
            return base.RunAsync(workingDirectory, arguments, cancellationToken, timeout, extraEnvironment);
        }
    }

    private sealed class LostWriteOutcomeGit(string outcome) : GitCli
    {
        public TaskCompletionSource Written { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override async Task<GitResult> RunAsync(string workingDirectory, IReadOnlyList<string> arguments,
            CancellationToken cancellationToken = default, TimeSpan? timeout = null,
            IReadOnlyDictionary<string, string>? extraEnvironment = null)
        {
            var isWrite = arguments.Count == 3 && arguments[0] == "branch"
                && arguments[1] == "lost-outcome" && arguments[2] == "HEAD";
            if (isWrite && outcome == "definite-failure") return GitResult.Fail("controlled failure");
            var result = await base.RunAsync(workingDirectory, arguments, cancellationToken, timeout, extraEnvironment);
            if (!isWrite || !result.Success) return result;
            Written.TrySetResult();
            if (outcome == "timeout") return GitResult.Timeout();
            if (outcome == "exception") throw new InvalidOperationException("controlled lost result");
            try { await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken); }
            catch (OperationCanceledException) when (outcome == "success-after-cancel") { return result; }
            throw new InvalidOperationException("The controlled write unexpectedly completed.");
        }
    }

    private sealed class GatedPreflightGit : GitCli
    {
        private int _gated;
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override async Task<GitResult> RunAsync(string workingDirectory, IReadOnlyList<string> arguments,
            CancellationToken cancellationToken = default, TimeSpan? timeout = null,
            IReadOnlyDictionary<string, string>? extraEnvironment = null)
        {
            if (arguments.Count == 2 && arguments[0] == "rev-parse" && arguments[1] == "HEAD"
                && Interlocked.Exchange(ref _gated, 1) == 0)
            {
                Entered.TrySetResult();
                await Release.Task.WaitAsync(cancellationToken);
            }
            return await base.RunAsync(workingDirectory, arguments, cancellationToken, timeout, extraEnvironment);
        }
    }

    private sealed class JobSandbox : IDisposable
    {
        public JobSandbox()
        {
            DirectoryPath = Path.Combine(Environment.CurrentDirectory, "job-restart-tests", Guid.NewGuid().ToString("N"));
            Workspace = Path.Combine(DirectoryPath, "workspace");
            Directory.CreateDirectory(Path.Combine(Workspace, "CF100A_Demo_Impl", ".git"));
            File.WriteAllText(Path.Combine(DirectoryPath, "no-database"), "fixture");
        }

        public string DirectoryPath { get; }
        public string Workspace { get; }

        public AppConfig Config() => new()
        {
            WorkspaceRoot = Workspace,
            AuditRoot = Path.Combine(DirectoryPath, "audit"),
            JobsRoot = Path.Combine(DirectoryPath, "jobs"),
            DatabasePath = Path.Combine(DirectoryPath, "no-database", "test.db"),
            JournalRoot = Path.Combine(DirectoryPath, "journal"),
            ExportsRoot = Path.Combine(DirectoryPath, "exports")
        };

        public void Dispose()
        {
            foreach (var file in Directory.EnumerateFiles(DirectoryPath, "*", SearchOption.AllDirectories))
                File.SetAttributes(file, File.GetAttributes(file) & ~FileAttributes.ReadOnly);
            Directory.Delete(DirectoryPath, recursive: true);
        }
    }
}
