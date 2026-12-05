using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using MbdGitTool.Core.Contracts;
using MbdGitTool.Host.Services;
using Xunit;

namespace MbdGitTool.Host.Tests;

public sealed class RepairJobIntegrationTests
{
    [Theory]
    [InlineData("REPAIR", false, false)]
    [InlineData("REPAIR", true, false)]
    [InlineData("RECLONE", false, false)]
    [InlineData("RECLONE", true, false)]
    [InlineData("REPAIR", false, true)]
    [InlineData("REPAIR", true, true)]
    [InlineData("RECLONE", false, true)]
    [InlineData("RECLONE", true, true)]
    public async Task InterruptedRollbackCollision_KeepsBackupPathThroughReconciliation(
        string kind, bool restart, bool failJournalClose)
    {
        using var fixture = new RepairFixture(kind);
        var git = new CancelAfterMutationGit(kind, fixture.Target);
        var journal = new OperationJournal(fixture.Config);
        using var snapshots = fixture.Snapshots();
        await fixture.InitializeSnapshotsAsync(snapshots);
        using var engine = new JobEngine(fixture.Config, snapshots, git, journal: journal);
        var accepted = engine.RunBatch(Parameters(kind));
        Assert.True(accepted.Ok, accepted.Error?.Message);
        var id = Assert.IsType<RunBatchResultDto>(accepted.Data).JobId;
        await git.Mutated.Task.WaitAsync(TimeSpan.FromSeconds(15));

        using (var lockedJournal = failJournalClose
            ? new FileStream(journal.FilePath, FileMode.Open, FileAccess.Read, FileShare.Read)
            : null)
        {
            if (restart)
                Assert.True(await engine.PrepareForRestartAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(15)));
            else
                Assert.True(engine.CancelJob(new CancelJobParams(id)).Ok);
            await WaitForJob(engine, id);
        }

        var backup = Assert.Single(Directory.GetFiles(fixture.Trash, "original.dat", SearchOption.AllDirectories));
        var backupDirectory = Path.GetDirectoryName(backup)!;
        Assert.Equal("original", File.ReadAllText(backup));
        Assert.Equal("partial", File.ReadAllText(Path.Combine(fixture.Target, "original.dat")));
        var item = Assert.Single(Assert.IsType<JobDto>(engine.GetJob(new GetJobParams(id)).Data).Items);
        Assert.Equal(restart ? "INTERRUPTED" : "CANCELED", item.State);
        Assert.Contains(backupDirectory, item.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("人工", item.Message, StringComparison.Ordinal);
        if (failJournalClose)
            Assert.Contains("日志", item.Message, StringComparison.Ordinal);
        Assert.Equal(BridgeErrorCodes.ConfirmRequired,
            engine.RetryFailed(new RetryFailedParams(id)).Error?.Code);

        engine.Dispose();
        using var replacementSnapshots = fixture.Snapshots();
        using var replacement = new JobEngine(fixture.Config, replacementSnapshots, journal: journal);
        new JournalReconciler(journal, new OperationAuditService(fixture.Config),
            observer: recovery => replacement.AnnotateReconcile(
                recovery.JobId, recovery.JobItemId, recovery.Status)).Reconcile();
        var restored = Assert.Single(Assert.IsType<JobDto>(replacement.GetJob(new GetJobParams(id)).Data).Items);
        Assert.Contains(backupDirectory, restored.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal("original", File.ReadAllText(backup));
        Assert.Equal(BridgeErrorCodes.ConfirmRequired,
            replacement.RetryFailed(new RetryFailedParams(id)).Error?.Code);
        Assert.Contains(backupDirectory,
            Assert.Single(Assert.Single(new JobStore(fixture.Config).Load(), job => job.Id == id).Items).Message,
            StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("CLONE", "ls-remote")]
    [InlineData("REPAIR", "init")]
    [InlineData("REPAIR", "remote")]
    [InlineData("REPAIR", "fetch")]
    [InlineData("REPAIR", "checkout")]
    [InlineData("REPAIR", "HEAD")]
    [InlineData("RECLONE", "status")]
    [InlineData("RECLONE", "upstream")]
    [InlineData("RECLONE", "rev-list")]
    [InlineData("RECLONE", "stash")]
    [InlineData("RECLONE", "clone")]
    [InlineData("RECLONE", "HEAD")]
    [InlineData("CLONE", "HEAD")]
    public async Task GitTimeoutAfterCommand_JournalsUnknownAndRequiresConfirmation(string kind, string step)
    {
        using var fixture = new RepairFixture(kind);
        if (step == "stash")
            fixture.AddStash();
        var git = new LostGitResult(step, definiteFailure: false, kind == "REPAIR" ? fixture.Target : null);
        var journal = new OperationJournal(fixture.Config);
        using var snapshots = fixture.Snapshots();
        await fixture.InitializeSnapshotsAsync(snapshots);
        using var engine = new JobEngine(fixture.Config, snapshots, git, journal: journal);
        var job = await RunAndWait(engine, Parameters(kind));

        Assert.True(git.Injected, $"The selected {kind}/{step} Git command did not succeed before the simulated timeout.");
        var entries = journal.ReadAll().Where(entry => entry.JobId == job.Id).ToArray();
        Assert.Equal(2, entries.Length);
        var item = Assert.Single(job.Items);
        Assert.True(entries[1].Status == OperationJournal.StatusReconciled,
            $"Expected unknown after {kind}/{step} timeout; journal={entries[1].Status}, code={item.ErrorCode}, message={item.Message}");
        Assert.Equal(JournalReconciler.UnknownApplied, entries[1].ReconcileStatus);
        Assert.Equal(BridgeErrorCodes.Timeout, item.ErrorCode);
        Assert.Equal(BridgeErrorCodes.ConfirmRequired,
            engine.RetryFailed(new RetryFailedParams(job.Id)).Error?.Code);
        if (kind == "CLONE")
        {
            if (step == "ls-remote")
                Assert.False(Directory.Exists(fixture.Target));
            else
                Assert.Equal("original", File.ReadAllText(Path.Combine(fixture.Target, "original.dat")));
        }
        else if (kind == "RECLONE" && step is "status" or "upstream" or "rev-list" or "stash")
        {
            Assert.Equal("original", File.ReadAllText(Path.Combine(fixture.Target, "original.dat")));
            Assert.False(Directory.Exists(fixture.Trash));
            if (step == "stash")
                Assert.NotEmpty(TestGit.Capture(fixture.Target, "rev-parse", "--verify", "refs/stash"));
        }
        else
        {
            var backup = kind == "REPAIR"
                ? Assert.Single(Directory.GetFiles(fixture.Trash, ".git", SearchOption.AllDirectories))
                : Assert.Single(Directory.GetFiles(fixture.Trash, "original.dat", SearchOption.AllDirectories));
            var backupDirectory = Path.GetDirectoryName(backup)!;
            Assert.Contains(backupDirectory, item.Message, StringComparison.OrdinalIgnoreCase);
            new JournalReconciler(journal, new OperationAuditService(fixture.Config),
                observer: recovery => engine.AnnotateReconcile(
                    recovery.JobId, recovery.JobItemId, recovery.Status)).Reconcile();
            var reconciled = Assert.Single(Assert.IsType<JobDto>(
                engine.GetJob(new GetJobParams(job.Id)).Data).Items);
            Assert.Contains(backupDirectory, reconciled.Message, StringComparison.OrdinalIgnoreCase);
        }
    }

    [Theory]
    [InlineData("CLONE", "ls-remote")]
    [InlineData("REPAIR", "init")]
    [InlineData("RECLONE", "clone")]
    public async Task Timeout_DoesNotAcceptUnconfirmedRetry(string kind, string step)
    {
        using var fixture = new RepairFixture(kind);
        var git = new LostGitResult(step, definiteFailure: false, kind == "REPAIR" ? fixture.Target : null);
        using var snapshots = fixture.Snapshots();
        await fixture.InitializeSnapshotsAsync(snapshots);
        using var engine = new JobEngine(fixture.Config, snapshots, git);
        var job = await RunAndWait(engine, Parameters(kind));

        Assert.True(git.Injected, $"The selected {kind}/{step} Git command did not time out.");
        var retry = engine.RetryFailed(new RetryFailedParams(job.Id));
        if (retry.Data is RetryFailedResultDto { Accepted: true, JobId: { } retryId })
            engine.CancelJob(new CancelJobParams(retryId));
        Assert.False(retry.Ok, $"An unconfirmed retry was accepted after {kind}/{step} timed out.");
        Assert.Equal(BridgeErrorCodes.ConfirmRequired, retry.Error?.Code);
    }

    [Fact]
    public async Task CanceledQueuedClone_RemainsUnstartedAndRetryableWithoutConfirmation()
    {
        using var fixture = new RepairFixture("REPAIR");
        var git = new CancelAfterMutationGit("REPAIR", fixture.Target);
        using var snapshots = fixture.Snapshots();
        await fixture.InitializeSnapshotsAsync(snapshots);
        using var engine = new JobEngine(fixture.Config, snapshots, git);
        var active = engine.RunBatch(Parameters("REPAIR"));
        Assert.True(active.Ok, active.Error?.Message);
        var activeId = Assert.IsType<RunBatchResultDto>(active.Data).JobId;
        await git.Mutated.Task.WaitAsync(TimeSpan.FromSeconds(15));
        var queued = engine.RunBatch(new RunBatchParams("CLONE", new[] { "CF200A_New" }, new[] { "IMPL" }));
        Assert.True(queued.Ok, queued.Error?.Message);
        var queuedId = Assert.IsType<RunBatchResultDto>(queued.Data).JobId;

        Assert.True(engine.CancelJob(new CancelJobParams(queuedId)).Ok);
        var canceled = Assert.Single(Assert.IsType<JobDto>(engine.GetJob(new GetJobParams(queuedId)).Data).Items);
        Assert.Equal("CANCELED", canceled.State);
        Assert.Null(canceled.StartedAt);
        Assert.False(Directory.Exists(Path.Combine(fixture.Workspace, "CF200A_New_Impl")));
        var retry = engine.RetryFailed(new RetryFailedParams(queuedId));
        Assert.True(retry.Ok, retry.Error?.Message);
        var retryJob = Assert.IsType<RetryFailedResultDto>(retry.Data);
        Assert.True(retryJob.Accepted);
        Assert.True(engine.CancelJob(new CancelJobParams(retryJob.JobId!)).Ok);
        Assert.True(engine.CancelJob(new CancelJobParams(activeId)).Ok);
        await WaitForJob(engine, activeId);
    }

    [Fact]
    public async Task Reclone_CanceledDuringStashPreflightDoesNotMoveOriginal()
    {
        using var fixture = new RepairFixture("RECLONE");
        fixture.AddStash();
        var git = new CancelAtStashGit();
        using var snapshots = fixture.Snapshots();
        await fixture.InitializeSnapshotsAsync(snapshots);
        using var engine = new JobEngine(fixture.Config, snapshots, git);
        var accepted = engine.RunBatch(Parameters("RECLONE"));
        Assert.True(accepted.Ok, accepted.Error?.Message);
        var id = Assert.IsType<RunBatchResultDto>(accepted.Data).JobId;
        await git.Entered.Task.WaitAsync(TimeSpan.FromSeconds(15));
        Assert.True(engine.CancelJob(new CancelJobParams(id)).Ok);
        var job = await WaitForJob(engine, id);

        var item = Assert.Single(job.Items);
        Assert.Equal("CANCELED", item.State);
        Assert.Null(item.ErrorCode);
        Assert.False(Directory.Exists(fixture.Trash));
        Assert.Equal("original", File.ReadAllText(Path.Combine(fixture.Target, "original.dat")));
        Assert.NotEmpty(TestGit.Capture(fixture.Target, "rev-parse", "--verify", "refs/stash"));
    }

    [Theory]
    [InlineData("REPAIR")]
    [InlineData("RECLONE")]
    public async Task ItemPersistenceFailure_KeepsBackupPathInMemoryAndOnRecovery(string kind)
    {
        using var fixture = new RepairFixture(kind);
        var git = new CancelAfterMutationGit(kind, fixture.Target);
        var store = new JobStore(fixture.Config);
        using var snapshots = fixture.Snapshots();
        await fixture.InitializeSnapshotsAsync(snapshots);
        using var engine = new JobEngine(fixture.Config, snapshots, git);
        var accepted = engine.RunBatch(Parameters(kind));
        Assert.True(accepted.Ok, accepted.Error?.Message);
        var id = Assert.IsType<RunBatchResultDto>(accepted.Data).JobId;
        await git.Mutated.Task.WaitAsync(TimeSpan.FromSeconds(15));

        using (var lockedStore = new FileStream(store.FilePath, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            Assert.True(engine.CancelJob(new CancelJobParams(id)).Ok);
            await WaitForJob(engine, id);
            var backup = Assert.Single(Directory.GetFiles(fixture.Trash, "original.dat", SearchOption.AllDirectories));
            var item = Assert.Single(Assert.IsType<JobDto>(engine.GetJob(new GetJobParams(id)).Data).Items);
            Assert.Equal("INTERRUPTED", item.State);
            Assert.Contains("保存", item.Message, StringComparison.Ordinal);
            Assert.Contains(Path.GetDirectoryName(backup)!, item.Message, StringComparison.OrdinalIgnoreCase);
        }

        Assert.True(await engine.PrepareForRestartAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(15)));
        var saved = Assert.Single(Assert.Single(store.Load(), job => job.Id == id).Items);
        var backupDirectory = Path.GetDirectoryName(
            Assert.Single(Directory.GetFiles(fixture.Trash, "original.dat", SearchOption.AllDirectories)))!;
        Assert.Contains(backupDirectory, saved.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Reconcile_LongRepairBackupPathIsNotTruncated()
    {
        using var fixture = new RepairFixture("CLONE");
        var longRoot = fixture.Workspace;
        for (var index = 0; index < 6; index++)
            longRoot = Path.Combine(longRoot, new string((char)('a' + index), 70));
        var backupDirectory = Path.Combine(longRoot, ".trash", "20260101000000", "CF100A_Demo_Impl.repair-backup");
        Directory.CreateDirectory(backupDirectory);
        File.WriteAllText(Path.Combine(backupDirectory, "original.dat"), "original");
        Assert.True(backupDirectory.Length > 500);

        var now = DateTime.UtcNow.ToString("O");
        var message = $"REPAIR 失败，原内容未能确认全部恢复；备份位置：{backupDirectory}；请人工检查原目录与备份";
        new JobStore(fixture.Config).Save(new[]
        {
            new StoredJob("long-backup", "REPAIR", "FAILED", now, now, now, new[]
            {
                new StoredJobItem("CF100A_Demo", "IMPL", "CF100A_Demo_Impl", "FAILED",
                    now, now, BridgeErrorCodes.Timeout, message, null, null, null)
            }, new StoredJobArguments(null, null, null, true, false, false, false, false, false, null),
                "tester", "fixture", SourceWorkspaceRoot: fixture.Workspace)
        });
        using var snapshots = fixture.Snapshots();
        using var engine = new JobEngine(fixture.Config, snapshots);

        engine.AnnotateReconcile("long-backup", "long-backup:1", JournalReconciler.UnknownApplied);

        var item = Assert.Single(Assert.IsType<JobDto>(engine.GetJob(new GetJobParams("long-backup")).Data).Items);
        Assert.Contains(backupDirectory, item.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains(JournalReconciler.UnknownApplied, item.Message, StringComparison.Ordinal);
        Assert.Equal("original", File.ReadAllText(Path.Combine(backupDirectory, "original.dat")));
    }

    [Fact]
    public async Task CanceledRepair_LongBackupPathSurvivesPersistenceAndReconciliation()
    {
        using var fixture = new RepairFixture("REPAIR", longWorkspace: true);
        var git = new CancelAfterMutationGit("REPAIR", fixture.Target, simulateGit: true);
        var journal = new OperationJournal(fixture.Config);
        using var snapshots = fixture.Snapshots();
        await fixture.InitializeSnapshotsAsync(snapshots);
        using var engine = new JobEngine(fixture.Config, snapshots, git, journal: journal);
        var accepted = engine.RunBatch(Parameters("REPAIR"));
        Assert.True(accepted.Ok, accepted.Error?.Message);
        var id = Assert.IsType<RunBatchResultDto>(accepted.Data).JobId;
        await git.Mutated.Task.WaitAsync(TimeSpan.FromSeconds(15));
        Assert.True(engine.CancelJob(new CancelJobParams(id)).Ok);
        var completed = await WaitForJob(engine, id);
        var backup = Assert.Single(Directory.GetFiles(fixture.Trash, "original.dat", SearchOption.AllDirectories));
        var backupDirectory = Path.GetDirectoryName(backup)!;
        Assert.True(backupDirectory.Length > 500);
        Assert.Contains(backupDirectory, Assert.Single(completed.Items).Message, StringComparison.OrdinalIgnoreCase);

        new JournalReconciler(journal, new OperationAuditService(fixture.Config),
            observer: recovery => engine.AnnotateReconcile(
                recovery.JobId, recovery.JobItemId, recovery.Status)).Reconcile();
        var reconciled = Assert.Single(Assert.IsType<JobDto>(engine.GetJob(new GetJobParams(id)).Data).Items);
        Assert.Contains(backupDirectory, reconciled.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal("original", File.ReadAllText(backup));
    }

    [Theory]
    [InlineData("REPAIR")]
    [InlineData("RECLONE")]
    public async Task ThrownCancellationAfterMutation_RollsBackAndReportsBackup(string kind)
    {
        using var fixture = new RepairFixture(kind);
        var git = new CancelAfterMutationGit(kind, fixture.Target, throwOnCancel: true);
        using var snapshots = fixture.Snapshots();
        await fixture.InitializeSnapshotsAsync(snapshots);
        using var engine = new JobEngine(fixture.Config, snapshots, git);
        var accepted = engine.RunBatch(Parameters(kind));
        Assert.True(accepted.Ok, accepted.Error?.Message);
        var id = Assert.IsType<RunBatchResultDto>(accepted.Data).JobId;
        var completion = WaitForJob(engine, id);
        if (await Task.WhenAny(git.Mutated.Task, completion) == completion)
        {
            var early = await completion;
            Assert.Fail($"The controlled {kind} operation ended before the selected Git step: "
                + string.Join(" | ", early.Items.Select(item => item.ErrorCode + ":" + item.Message)));
        }
        Assert.True(engine.CancelJob(new CancelJobParams(id)).Ok);
        var completed = await completion;

        var backup = Assert.Single(Directory.GetFiles(fixture.Trash, "original.dat", SearchOption.AllDirectories));
        Assert.Equal("original", File.ReadAllText(backup));
        Assert.Contains(Path.GetDirectoryName(backup)!, Assert.Single(completed.Items).Message,
            StringComparison.OrdinalIgnoreCase);
        Assert.Equal(BridgeErrorCodes.ConfirmRequired,
            engine.RetryFailed(new RetryFailedParams(id)).Error?.Code);
    }

    [Theory]
    [InlineData("REPAIR")]
    [InlineData("RECLONE")]
    public async Task SuccessRacingCancellation_ReportsOriginalAbsoluteBackupPath(string kind)
    {
        using var fixture = new RepairFixture(kind);
        var git = new CancelAfterMutationGit(kind, fixture.Target, successAfterCancel: true);
        using var snapshots = fixture.Snapshots();
        await fixture.InitializeSnapshotsAsync(snapshots);
        using var engine = new JobEngine(fixture.Config, snapshots, git);
        var accepted = engine.RunBatch(Parameters(kind));
        Assert.True(accepted.Ok, accepted.Error?.Message);
        var id = Assert.IsType<RunBatchResultDto>(accepted.Data).JobId;
        var completion = WaitForJob(engine, id);
        if (await Task.WhenAny(git.Mutated.Task, completion) == completion)
        {
            var early = await completion;
            Assert.Fail($"The controlled {kind} operation ended before the selected Git step: "
                + string.Join(" | ", early.Items.Select(item => item.ErrorCode + ":" + item.Message)));
        }
        Assert.True(engine.CancelJob(new CancelJobParams(id)).Ok);
        var completed = await completion;

        var backup = Assert.Single(Directory.GetFiles(fixture.Trash, "original.dat", SearchOption.AllDirectories));
        var item = Assert.Single(completed.Items);
        Assert.Equal("CANCELED", item.State);
        Assert.Equal("original", File.ReadAllText(backup));
        Assert.Contains(Path.GetDirectoryName(backup)!, item.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(BridgeErrorCodes.ConfirmRequired,
            engine.RetryFailed(new RetryFailedParams(id)).Error?.Code);
    }

    [Theory]
    [InlineData("CLONE", "ls-remote")]
    [InlineData("REPAIR", "init")]
    [InlineData("RECLONE", "clone")]
    public async Task DefiniteGitFailure_RemainsFailedAndRetryableWithoutConfirmation(string kind, string step)
    {
        using var fixture = new RepairFixture(kind);
        var git = new LostGitResult(step, definiteFailure: true, kind == "REPAIR" ? fixture.Target : null);
        var journal = new OperationJournal(fixture.Config);
        using var snapshots = fixture.Snapshots();
        await fixture.InitializeSnapshotsAsync(snapshots);
        using var engine = new JobEngine(fixture.Config, snapshots, git, journal: journal);
        var job = await RunAndWait(engine, Parameters(kind));

        Assert.True(git.Injected, $"The selected {kind}/{step} Git command was not reached.");
        var entry = journal.ReadAll().Last(record => record.JobId == job.Id);
        Assert.Equal(OperationJournal.StatusFailed, entry.Status);
        Assert.NotEqual(BridgeErrorCodes.Timeout, Assert.Single(job.Items).ErrorCode);
        if (kind != "CLONE")
            Assert.Equal("original", File.ReadAllText(Path.Combine(fixture.Target, "original.dat")));
        var retry = engine.RetryFailed(new RetryFailedParams(job.Id));
        Assert.True(retry.Ok, retry.Error?.Message);
        var accepted = Assert.IsType<RetryFailedResultDto>(retry.Data);
        Assert.True(accepted.Accepted);
        await WaitForJob(engine, accepted.JobId!);
    }

    private static RunBatchParams Parameters(string kind)
    {
        var args = JsonSerializer.SerializeToElement(new { confirm = true, confirmText = "CF100A_Demo" })
            .EnumerateObject().ToDictionary(property => property.Name, property => property.Value.Clone());
        return new RunBatchParams(kind, new[] { "CF100A_Demo" }, new[] { "IMPL" }, args);
    }

    private static async Task<JobDto> RunAndWait(JobEngine engine, RunBatchParams parameters)
    {
        var accepted = engine.RunBatch(parameters);
        Assert.True(accepted.Ok, accepted.Error?.Message);
        return await WaitForJob(engine, Assert.IsType<RunBatchResultDto>(accepted.Data).JobId);
    }

    private static async Task<JobDto> WaitForJob(JobEngine engine, string id)
    {
        var watch = Stopwatch.StartNew();
        while (watch.Elapsed < TimeSpan.FromSeconds(15))
        {
            var job = Assert.IsType<JobDto>(engine.GetJob(new GetJobParams(id)).Data);
            if (job.State is not ("PENDING" or "RUNNING"))
                return job;
            await Task.Delay(25);
        }
        throw new TimeoutException("Controlled Git job did not finish.");
    }

    private sealed class RepairFixture : IDisposable
    {
        private readonly TempWorkspace _workspace = new();
        private readonly bool _longWorkspace;

        public RepairFixture(string kind, bool longWorkspace = false)
        {
            _longWorkspace = longWorkspace;
            var root = _workspace.Root;
            var workspace = _workspace.Dir("ws");
            if (longWorkspace)
            {
                for (var index = 0; index < 6; index++)
                    workspace = Path.Combine(workspace, new string((char)('a' + index), 70));
                Directory.CreateDirectory(workspace);
            }
            Workspace = workspace;
            Target = Path.Combine(Workspace, "CF100A_Demo_Impl");
            var remoteRoot = _workspace.Dir("remote");
            var organization = _workspace.Dir("remote", "org");
            var bare = Path.Combine(organization, "CF100A_Demo_Impl.git");
            TestGit.Run(root, "init", "--bare", "-q", "--initial-branch=main", bare);
            var seed = _workspace.Dir("seed");
            TestGit.Run(seed, "init", "-q", "--initial-branch=main");
            TestGit.ConfigureIdentity(seed);
            File.WriteAllText(Path.Combine(seed, "original.dat"), "original");
            TestGit.CommitAll(seed, "fixture");
            TestGit.Run(seed, "remote", "add", "origin", bare);
            TestGit.Run(seed, "push", "-q", "-u", "origin", "main");

            if (kind == "REPAIR" && longWorkspace)
            {
                Directory.CreateDirectory(Target);
                File.WriteAllText(Path.Combine(Target, ".git"), "invalid gitdir");
                File.WriteAllText(Path.Combine(Target, "original.dat"), "original");
            }
            else if (kind is "REPAIR" or "RECLONE")
            {
                TestGit.Run(Workspace, "clone", "-q", bare, Target);
            }

            Config = new AppConfig
            {
                WorkspaceRoot = Workspace,
                GiteaBaseUrl = new Uri(remoteRoot + Path.DirectorySeparatorChar).AbsoluteUri.TrimEnd('/'),
                GiteaOrg = "org",
                AuditRoot = Path.Combine(root, "audit"),
                JobsRoot = Path.Combine(root, "jobs"),
                JournalRoot = Path.Combine(root, "journal"),
                DatabasePath = Path.Combine(root, "database", "audit.db"),
                ExportsRoot = Path.Combine(root, "exports")
            };
        }

        public string Workspace { get; }
        public string Target { get; }
        public string Trash => Path.Combine(Workspace, ".trash");
        public AppConfig Config { get; }

        public SnapshotService Snapshots() => new(Config with { GiteaBaseUrl = null, GiteaOrg = null });

        public void AddStash()
        {
            TestGit.ConfigureIdentity(Target);
            File.WriteAllText(Path.Combine(Target, "stashed.dat"), "stash");
            TestGit.Run(Target, "add", "stashed.dat");
            TestGit.Run(Target, "stash", "push", "-q", "-m", "fixture");
        }

        public async Task InitializeSnapshotsAsync(SnapshotService snapshots)
        {
            if (!_longWorkspace)
            {
                await snapshots.RefreshAsync(CancellationToken.None);
                return;
            }

            var snapshot = TestData.Snapshot(Workspace, new ComponentSpec("CF100A_Demo", new[]
            {
                new RepoSpec("IMPL", Target, State: "INVALID")
            }));
            typeof(SnapshotService).GetMethod("PublishUnsafe", BindingFlags.Instance | BindingFlags.NonPublic)!
                .Invoke(snapshots, new object[] { snapshot });
            snapshots.Dispose();
        }

        public void Dispose() => _workspace.Dispose();
    }

    private static void DamageRepairMetadata(string target)
    {
        var metadata = Path.Combine(target, ".git");
        var fixtureRoot = Path.GetDirectoryName(Path.GetDirectoryName(target)!)!;
        Directory.Move(metadata, Path.Combine(fixtureRoot, "displaced-metadata"));
        File.WriteAllText(metadata, "invalid gitdir");
    }

    private sealed class CancelAfterMutationGit(
        string kind, string target, bool simulateGit = false, bool throwOnCancel = false,
        bool successAfterCancel = false) : GitCli
    {
        private bool _metadataDamaged;
        public TaskCompletionSource Mutated { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override async Task<GitResult> RunAsync(string workingDirectory, IReadOnlyList<string> arguments,
            CancellationToken cancellationToken = default, TimeSpan? timeout = null,
            IReadOnlyDictionary<string, string>? extraEnvironment = null)
        {
            if (kind == "REPAIR" && !simulateGit && !_metadataDamaged
                && string.Equals(workingDirectory, target, StringComparison.OrdinalIgnoreCase)
                && arguments.Count == 2 && arguments[0] == "rev-parse" && arguments[1] == "HEAD")
            {
                DamageRepairMetadata(target);
                _metadataDamaged = true;
            }
            var stop = arguments.Count > 0
                && ((kind == "REPAIR" && arguments[0] == (successAfterCancel ? "checkout" : "init"))
                    || (kind == "RECLONE" && arguments[0] == "clone"));
            GitResult result;
            if (simulateGit && stop)
            {
                Directory.CreateDirectory(Path.Combine(target, ".git"));
                result = new GitResult(0, "", "");
            }
            else if (simulateGit)
            {
                result = GitResult.Fail("invalid fixture HEAD");
            }
            else
            {
                result = await base.RunAsync(workingDirectory, arguments, cancellationToken, timeout, extraEnvironment);
            }
            if (!stop || !result.Success) return result;
            File.WriteAllText(Path.Combine(target, "original.dat"), "partial");
            Mutated.TrySetResult();
            try { await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken); }
            catch (OperationCanceledException)
            {
                if (throwOnCancel) throw;
                return successAfterCancel ? result : GitResult.Cancelled();
            }
            throw new InvalidOperationException("The controlled Git operation unexpectedly completed.");
        }
    }

    private sealed class LostGitResult(string step, bool definiteFailure, string? repairTarget) : GitCli
    {
        private bool _operationCompleted;
        private bool _metadataDamaged;
        public bool Injected { get; private set; }

        public override async Task<GitResult> RunAsync(string workingDirectory, IReadOnlyList<string> arguments,
            CancellationToken cancellationToken = default, TimeSpan? timeout = null,
            IReadOnlyDictionary<string, string>? extraEnvironment = null)
        {
            if (repairTarget is not null && !_metadataDamaged
                && string.Equals(workingDirectory, repairTarget, StringComparison.OrdinalIgnoreCase)
                && arguments.Count == 2 && arguments[0] == "rev-parse" && arguments[1] == "HEAD")
            {
                DamageRepairMetadata(repairTarget);
                _metadataDamaged = true;
            }
            var match = step switch
            {
                "HEAD" => _operationCompleted && arguments.Count == 2
                    && arguments[0] == "rev-parse" && arguments[1] == "HEAD",
                "upstream" => arguments.Count > 0 && arguments[0] == "rev-parse" && arguments.Contains("@{upstream}"),
                "stash" => arguments.Count > 0 && arguments[0] == "rev-parse" && arguments.Contains("refs/stash"),
                _ => arguments.Count > 0 && arguments[0] == step
                    && (step != "remote" || (arguments.Count > 1 && arguments[1] == "add"))
            };
            if (match && definiteFailure)
            {
                Injected = true;
                return GitResult.Fail("fatal: repository not found");
            }
            var result = await base.RunAsync(workingDirectory, arguments, cancellationToken, timeout, extraEnvironment);
            if (result.Success && arguments.Count > 0 && arguments[0] is "clone" or "checkout")
                _operationCompleted = true;
            if (match && result.Success)
            {
                Injected = true;
                return GitResult.Timeout();
            }
            return result;
        }
    }

    private sealed class CancelAtStashGit : GitCli
    {
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override async Task<GitResult> RunAsync(string workingDirectory, IReadOnlyList<string> arguments,
            CancellationToken cancellationToken = default, TimeSpan? timeout = null,
            IReadOnlyDictionary<string, string>? extraEnvironment = null)
        {
            var result = await base.RunAsync(workingDirectory, arguments, cancellationToken, timeout, extraEnvironment);
            if (arguments.Count == 0 || arguments[0] != "rev-parse" || !arguments.Contains("refs/stash"))
                return result;
            Assert.True(result.Success);
            Entered.TrySetResult();
            try { await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken); }
            catch (OperationCanceledException) { return GitResult.Cancelled(); }
            throw new InvalidOperationException("The controlled stash preflight unexpectedly completed.");
        }
    }
}
