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

public sealed class JournalIntegrityTests
{
    [Fact]
    public async Task SingleRepoWrite_DoesNotMutateRepositoryWhenJournalCannotBeWritten()
    {
        using var fixture = GitRemoteFixture.Create();
        var blocked = Path.Combine(fixture.Root, "not-a-directory");
        File.WriteAllText(blocked, "occupied");
        var journal = new OperationJournal(blocked);
        File.WriteAllText(Path.Combine(fixture.CloneB, "changes.txt"), "pending change");
        TestGit.Run(fixture.CloneB, "add", "changes.txt");
        var originalHead = GitRemoteFixture.Head(fixture.CloneB);
        var index = TestData.Index(fixture.Root, new ComponentSpec("CF100A_Demo", new[]
        {
            new RepoSpec("IMPL", fixture.CloneB, State: "DIRTY", HeadSha: originalHead)
        }));
        var args = new Dictionary<string, JsonElement>
        {
            ["confirm"] = JsonSerializer.SerializeToElement(true),
            ["message"] = JsonSerializer.SerializeToElement("pending change")
        };

        var result = await new RepoActionService(journal: journal).RunAsync(
            new RunRepoActionParams("CF100A_Demo", "IMPL", "COMMIT", args), index);

        Assert.False(result.Ok);
        Assert.Contains("日志", result.Error!.Message, StringComparison.Ordinal);
        Assert.Equal(originalHead, GitRemoteFixture.Head(fixture.CloneB));
        Assert.Contains("changes.txt", TestGit.Capture(fixture.CloneB, "status", "--porcelain"), StringComparison.Ordinal);
    }

    [Fact]
    public async Task BackupRestore_DoesNotCreateRefsOrResetWhenJournalCannotBeWritten()
    {
        using var fixture = GitRemoteFixture.Create();
        var blocked = Path.Combine(fixture.Root, "not-a-directory");
        File.WriteAllText(blocked, "occupied");
        var journal = new OperationJournal(blocked);
        var originalHead = GitRemoteFixture.Head(fixture.CloneB);
        const string backupRef = "refs/backup/sync/20260101000000/IMPL";
        TestGit.Run(fixture.CloneB, "update-ref", backupRef, originalHead);
        var originalRefs = TestGit.Capture(fixture.CloneB, "for-each-ref", "--format=%(refname)", "refs/backup/");

        var (result, error) = await new BackupRefService(journal: journal).RestoreAsync(
            fixture.CloneB, "IMPL", backupRef);

        Assert.Null(result);
        Assert.NotNull(error);
        Assert.Contains("日志", error.Message, StringComparison.Ordinal);
        Assert.Equal(originalHead, GitRemoteFixture.Head(fixture.CloneB));
        Assert.Equal(originalRefs, TestGit.Capture(fixture.CloneB, "for-each-ref", "--format=%(refname)", "refs/backup/"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Fetch_TimeoutOrCancellationAfterWrite_RecordsUnknownResult(bool canceled)
    {
        using var fixture = GitRemoteFixture.Create();
        var oldRemoteHead = TestGit.Capture(fixture.CloneB, "rev-parse", "refs/remotes/origin/main").Trim();
        fixture.CommitAndPushFromA("new_remote_commit");
        var journal = new OperationJournal(Config(fixture.Root));
        using var cancellation = new CancellationTokenSource();
        var actions = new RepoActionService(
            git: new AppliedFetchWithLostResultGitCli(canceled ? cancellation : null), journal: journal);
        var index = TestData.Index(fixture.Root, new ComponentSpec("CF100A_Demo", new[]
        {
            new RepoSpec("IMPL", fixture.CloneB, State: "SYNCED", HeadSha: GitRemoteFixture.Head(fixture.CloneB))
        }));
        var parameters = new RunRepoActionParams("CF100A_Demo", "IMPL", "FETCH", null);

        if (canceled)
        {
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                actions.RunAsync(parameters, index, cancellation.Token));
        }
        else
        {
            var result = await actions.RunAsync(parameters, index, cancellation.Token);
            Assert.False(result.Ok);
            Assert.Equal(BridgeErrorCodes.Timeout, result.Error!.Code);
            Assert.Contains("人工核对", result.Error.Message, StringComparison.Ordinal);
        }

        Assert.NotEqual(oldRemoteHead,
            TestGit.Capture(fixture.CloneB, "rev-parse", "refs/remotes/origin/main").Trim());
        var records = journal.ReadAll();
        Assert.Equal(OperationJournal.StatusStarted, records[0].Status);
        Assert.Equal(OperationJournal.StatusReconciled, records[^1].Status);
        Assert.Equal(JournalReconciler.UnknownApplied, records[^1].ReconcileStatus);
        Assert.Equal(BridgeErrorCodes.ReconcileUnknown, records[^1].ErrorCode);
    }

    [Fact]
    public async Task BackupRestore_TimeoutAfterReset_RecordsUnknownInsteadOfClaimingSafeRetry()
    {
        using var fixture = GitRemoteFixture.Create();
        var target = GitRemoteFixture.Head(fixture.CloneB);
        const string backupRef = "refs/backup/sync/20260101000000/IMPL";
        TestGit.Run(fixture.CloneB, "update-ref", backupRef, target);
        File.WriteAllText(Path.Combine(fixture.CloneB, "later.txt"), "later");
        TestGit.CommitAll(fixture.CloneB, "later");
        Assert.NotEqual(target, GitRemoteFixture.Head(fixture.CloneB));
        var journal = new OperationJournal(Config(fixture.Root));

        var (result, error) = await new BackupRefService(
            git: new AppliedResetWithLostResultGitCli(), journal: journal)
            .RestoreAsync(fixture.CloneB, "IMPL", backupRef);

        Assert.Null(result);
        Assert.NotNull(error);
        Assert.Contains("人工核对", error.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("可重试", error.Message, StringComparison.Ordinal);
        Assert.Equal(target, GitRemoteFixture.Head(fixture.CloneB));
        var records = journal.ReadAll();
        Assert.Equal(OperationJournal.StatusReconciled, records[^1].Status);
        Assert.Equal(JournalReconciler.UnknownApplied, records[^1].ReconcileStatus);
    }

    [Fact]
    public async Task Fetch_CanceledAfterGitReturns_DoesNotReportSuccess()
    {
        using var fixture = GitRemoteFixture.Create();
        fixture.CommitAndPushFromA("new_remote_commit");
        var journal = new OperationJournal(Config(fixture.Root));
        using var cancellation = new CancellationTokenSource();
        var actions = new RepoActionService(
            git: new AppliedFetchThenCancelGitCli(cancellation), journal: journal);
        var index = TestData.Index(fixture.Root, new ComponentSpec("CF100A_Demo", new[]
        {
            new RepoSpec("IMPL", fixture.CloneB, State: "SYNCED", HeadSha: GitRemoteFixture.Head(fixture.CloneB))
        }));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => actions.RunAsync(
            new RunRepoActionParams("CF100A_Demo", "IMPL", "FETCH", null), index, cancellation.Token));

        var last = journal.ReadAll()[^1];
        Assert.Equal(OperationJournal.StatusReconciled, last.Status);
        Assert.Equal(JournalReconciler.UnknownApplied, last.ReconcileStatus);
    }

    [Fact]
    public async Task StartupRecovery_BlocksWritesWhenReconciliationCannotBeRecorded()
    {
        using var workspace = new TempWorkspace();
        var config = Config(workspace.Root);
        var journal = new OperationJournal(config);
        Assert.NotNull(journal.Begin("FETCH", "CF100A_Demo", "IMPL", null));
        using var readOnlyJournal = new FileStream(
            journal.FilePath, FileMode.Open, FileAccess.Read, FileShare.Read);
        using var snapshots = new SnapshotService(config);
        using var router = new HostCommandRouter(config, snapshots);

        await Assert.ThrowsAsync<IOException>(() => router.StartupReconcile);
        var result = await router.DispatchAsync("bindComponent",
            JsonSerializer.SerializeToElement(new { componentId = "CF100A_Demo" }), CancellationToken.None);
        Assert.False(result.Ok);
        Assert.Equal(BridgeErrorCodes.Internal, result.Error!.Code);
        Assert.Contains("恢复", result.Error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Recovery_DoesNotDuplicateAuditAfterJournalWriteFailureAndRetry()
    {
        using var workspace = new TempWorkspace();
        var config = Config(workspace.Root);
        var journal = new OperationJournal(config);
        Assert.NotNull(journal.Begin("FETCH", "CF100A_Demo", "IMPL", null));
        var audit = new OperationAuditService(config);
        var reconciler = new JournalReconciler(journal, audit);
        using (var readOnlyJournal = new FileStream(
            journal.FilePath, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            Assert.Throws<IOException>(() => reconciler.Reconcile());
        }

        reconciler.Reconcile();

        Assert.Single(File.ReadAllLines(audit.FilePath));
        Assert.Equal(OperationJournal.StatusReconciled, journal.ReadAll()[^1].Status);
    }

    [Fact]
    public async Task FailedStartupRecovery_DoesNotRunAutomaticOrJobQueryCleanup()
    {
        using var workspace = new TempWorkspace();
        var config = Config(workspace.Root);
        var oldTrash = Path.Combine(workspace.Root, ".trash", "20200101000000", "keep.txt");
        Directory.CreateDirectory(Path.GetDirectoryName(oldTrash)!);
        File.WriteAllText(oldTrash, "retain until recovery is fixed");
        var journal = new OperationJournal(config);
        Directory.CreateDirectory(journal.DirectoryPath);
        File.WriteAllText(journal.FilePath, "{\"id\":");
        using var snapshots = new SnapshotService(config);
        using var router = new HostCommandRouter(config, snapshots);

        await Assert.ThrowsAsync<IOException>(() => router.StartupReconcile);
        await router.StartupRetention;
        var jobs = await router.DispatchAsync("getJobs", JsonSerializer.SerializeToElement(new { }), CancellationToken.None);

        Assert.True(jobs.Ok, jobs.Error?.Message);
        Assert.True(File.Exists(oldTrash), "自动保留清理不得绕过启动恢复门禁");
    }

    [Fact]
    public async Task RetentionCleanup_DoesNotDeleteTrashWhenJournalCannotBeWritten()
    {
        using var workspace = new TempWorkspace();
        var config = Config(workspace.Root);
        using var snapshots = new SnapshotService(config);
        using var router = new HostCommandRouter(config, snapshots);
        await router.StartupReconcile;
        await router.StartupRetention;
        var oldTrash = Path.Combine(workspace.Root, ".trash", "20200101000000", "keep.txt");
        Directory.CreateDirectory(Path.GetDirectoryName(oldTrash)!);
        File.WriteAllText(oldTrash, "retain on journal failure");
        var journal = new OperationJournal(config);
        Directory.CreateDirectory(journal.DirectoryPath);
        if (!File.Exists(journal.FilePath)) File.WriteAllText(journal.FilePath, string.Empty);
        using var readOnlyJournal = new FileStream(
            journal.FilePath, FileMode.Open, FileAccess.Read, FileShare.Read);

        var result = await router.DispatchAsync("cleanupRetention",
            JsonSerializer.SerializeToElement(new { }), CancellationToken.None);

        Assert.False(result.Ok);
        Assert.True(File.Exists(oldTrash), "写前日志不可用时不得执行保留清理");
    }

    [Fact]
    public async Task RetentionCleanup_RecordsStartAndCompletionAroundDeletion()
    {
        using var workspace = new TempWorkspace();
        var config = Config(workspace.Root);
        using var snapshots = new SnapshotService(config);
        using var router = new HostCommandRouter(config, snapshots);
        await router.StartupReconcile;
        await router.StartupRetention;
        var oldTrash = Path.Combine(workspace.Root, ".trash", "20200101000000", "old.txt");
        Directory.CreateDirectory(Path.GetDirectoryName(oldTrash)!);
        File.WriteAllText(oldTrash, "expired");

        var result = await router.DispatchAsync("cleanupRetention",
            JsonSerializer.SerializeToElement(new { }), CancellationToken.None);

        Assert.True(result.Ok, result.Error?.Message);
        Assert.False(File.Exists(oldTrash));
        var cleanups = new OperationJournal(config).ReadAll()
            .Where(entry => entry.Action == "CLEANUP_RETENTION")
            .GroupBy(entry => entry.Id)
            .ToArray();
        Assert.NotEmpty(cleanups);
        Assert.Equal(new[] { OperationJournal.StatusStarted, OperationJournal.StatusDone },
            cleanups[^1].Select(entry => entry.Status));
    }

    [Theory]
    [InlineData("{\"id\":")]
    [InlineData("{\"status\":\"DONE\"}")]
    [InlineData("{\"id\":\"entry\",\"status\":\"GARBLED\"}")]
    [InlineData("{\"id\":\"entry\",\"status\":\"RECONCILED\"}")]
    [InlineData("{\"id\":\"entry\",\"status\":\"STARTED\",\"jobId\":42}")]
    public async Task CorruptJournal_BlocksWritesInsteadOfDiscardingPotentialOperations(string corruptLine)
    {
        using var workspace = new TempWorkspace();
        var config = Config(workspace.Root);
        var journal = new OperationJournal(config);
        Directory.CreateDirectory(journal.DirectoryPath);
        File.WriteAllText(journal.FilePath,
            "{\"id\":\"entry\",\"status\":\"STARTED\"}\n" + corruptLine + "\n");
        using var snapshots = new SnapshotService(config);
        using var router = new HostCommandRouter(config, snapshots);

        await Assert.ThrowsAsync<IOException>(() => router.StartupReconcile);
        var result = await router.DispatchAsync("bindComponent",
            JsonSerializer.SerializeToElement(new { componentId = "CF100A_Demo" }), CancellationToken.None);

        Assert.False(result.Ok);
        Assert.Equal(BridgeErrorCodes.Internal, result.Error!.Code);
        Assert.Contains("恢复", result.Error.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TruncatedJournalCannotReleaseAnUnreviewedBackup(bool retainValidPrefix)
    {
        using var workspace = new TempWorkspace();
        var config = Config(workspace.Root);
        var journal = new OperationJournal(config);
        var earlier = journal.Begin("FETCH", "Other", "IMPL", null)!;
        Assert.True(journal.Complete(earlier, null));
        var intactPrefix = File.ReadAllBytes(journal.FilePath);
        var affectedPath = Path.Combine(workspace.Root, "Demo_Impl");
        var unknown = journal.Begin("RECLONE", "Demo", "IMPL", null, affectedPath)!;
        Assert.True(journal.MarkUnknown(unknown));
        var backup = Path.Combine(workspace.Root, ".trash", "20200101000000", "Demo_Impl", "keep.txt");
        Directory.CreateDirectory(Path.GetDirectoryName(backup)!);
        File.WriteAllText(backup, "retain on journal truncation");

        File.WriteAllBytes(journal.FilePath, retainValidPrefix ? intactPrefix : Array.Empty<byte>());

        using var snapshots = new SnapshotService(config);
        using var router = new HostCommandRouter(config, snapshots);
        await Assert.ThrowsAsync<IOException>(() => router.StartupReconcile);
        await router.StartupRetention;
        Assert.True(File.Exists(backup));
    }

    [Fact]
    public void EmptyLegacyPresenceMarkerCannotProveEmptyJournalWasNeverTruncated()
    {
        using var workspace = new TempWorkspace();
        var journal = new OperationJournal(Config(workspace.Root));
        Directory.CreateDirectory(journal.DirectoryPath);
        File.WriteAllText(journal.FilePath, string.Empty);
        File.WriteAllText(journal.FilePath + ".present", string.Empty);

        Assert.Throws<IOException>(() => new OperationJournal(Config(workspace.Root)).ReadAll());
    }

    [Fact]
    public async Task MissingIntegrityMarkerCannotTurnTruncatedJournalIntoTrustedLegacyData()
    {
        using var workspace = new TempWorkspace();
        var config = Config(workspace.Root);
        var journal = new OperationJournal(config);
        var first = journal.Begin("FETCH", "Other", "IMPL", null)!;
        Assert.True(journal.Complete(first, null));
        var prefix = File.ReadAllBytes(journal.FilePath);
        var unknown = journal.Begin("DELETE", "Demo", "IMPL", null,
            Path.Combine(workspace.Root, "Demo_Impl"))!;
        Assert.True(journal.MarkUnknown(unknown));
        var backup = Path.Combine(workspace.Root, ".trash", "20200101000000", "Demo_Impl", "keep.txt");
        Directory.CreateDirectory(Path.GetDirectoryName(backup)!);
        File.WriteAllText(backup, "retain on missing marker");

        File.WriteAllBytes(journal.FilePath, prefix);
        File.Delete(journal.FilePath + ".present");
        using var snapshots = new SnapshotService(config);
        using var router = new HostCommandRouter(config, snapshots);

        await Assert.ThrowsAsync<IOException>(() => router.StartupReconcile);
        await router.StartupRetention;
        Assert.True(File.Exists(backup));
    }

    [Fact]
    public async Task CorruptExistingJournalPreventsDirectRepositoryWrite()
    {
        using var fixture = GitRemoteFixture.Create();
        var journal = new OperationJournal(Config(fixture.Root));
        Directory.CreateDirectory(journal.DirectoryPath);
        File.WriteAllText(journal.FilePath, "{\"id\":broken\n");
        File.WriteAllText(Path.Combine(fixture.CloneB, "changes.txt"), "pending change");
        TestGit.Run(fixture.CloneB, "add", "changes.txt");
        var originalHead = GitRemoteFixture.Head(fixture.CloneB);
        var index = TestData.Index(fixture.Root, new ComponentSpec("CF100A_Demo", new[]
        {
            new RepoSpec("IMPL", fixture.CloneB, State: "DIRTY", HeadSha: originalHead)
        }));
        var args = new Dictionary<string, JsonElement>
        {
            ["confirm"] = JsonSerializer.SerializeToElement(true),
            ["message"] = JsonSerializer.SerializeToElement("pending change")
        };

        var result = await new RepoActionService(journal: journal).RunAsync(
            new RunRepoActionParams("CF100A_Demo", "IMPL", "COMMIT", args), index);

        Assert.False(result.Ok);
        Assert.Equal(originalHead, GitRemoteFixture.Head(fixture.CloneB));
        Assert.Contains("changes.txt",
            TestGit.Capture(fixture.CloneB, "status", "--porcelain"), StringComparison.Ordinal);
    }

    private static AppConfig Config(string root) => TestAudit.NewConfig(root) with
    {
        AuditRoot = Path.Combine(root, "audit"),
        JobsRoot = Path.Combine(root, "jobs"),
        JournalRoot = Path.Combine(root, "journal"),
        DatabasePath = Path.Combine(root, "db", "mbd.db"),
        ExportsRoot = Path.Combine(root, "exports")
    };

    private sealed class AppliedFetchWithLostResultGitCli(CancellationTokenSource? cancellation) : GitCli
    {
        public override async Task<GitResult> RunAsync(
            string workingDirectory,
            IReadOnlyList<string> arguments,
            CancellationToken cancellationToken = default,
            TimeSpan? timeout = null,
            IReadOnlyDictionary<string, string>? extraEnvironment = null)
        {
            var result = await base.RunAsync(
                workingDirectory, arguments, cancellationToken, timeout, extraEnvironment);
            if (arguments.Count == 0 || arguments[0] != "fetch") return result;
            Assert.True(result.Success);
            if (cancellation is null) return GitResult.Timeout();
            cancellation.Cancel();
            return GitResult.Cancelled();
        }
    }

    private sealed class AppliedResetWithLostResultGitCli : GitCli
    {
        public override async Task<GitResult> RunAsync(
            string workingDirectory,
            IReadOnlyList<string> arguments,
            CancellationToken cancellationToken = default,
            TimeSpan? timeout = null,
            IReadOnlyDictionary<string, string>? extraEnvironment = null)
        {
            var result = await base.RunAsync(
                workingDirectory, arguments, cancellationToken, timeout, extraEnvironment);
            if (arguments.Count == 0 || arguments[0] != "reset") return result;
            Assert.True(result.Success);
            return GitResult.Timeout();
        }
    }

    private sealed class AppliedFetchThenCancelGitCli(CancellationTokenSource cancellation) : GitCli
    {
        public override async Task<GitResult> RunAsync(
            string workingDirectory,
            IReadOnlyList<string> arguments,
            CancellationToken cancellationToken = default,
            TimeSpan? timeout = null,
            IReadOnlyDictionary<string, string>? extraEnvironment = null)
        {
            var result = await base.RunAsync(
                workingDirectory, arguments, cancellationToken, timeout, extraEnvironment);
            if (arguments.Count > 0 && arguments[0] == "fetch")
            {
                Assert.True(result.Success);
                cancellation.Cancel();
            }
            return result;
        }
    }
}
