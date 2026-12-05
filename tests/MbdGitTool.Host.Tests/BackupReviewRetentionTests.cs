using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.Sqlite;
using Microsoft.Win32.SafeHandles;
using MbdGitTool.Core.Contracts;
using MbdGitTool.Core.Security;
using MbdGitTool.Host.Bridge;
using MbdGitTool.Host.Services;

namespace MbdGitTool.Host.Tests;

public sealed class BackupReviewRetentionTests
{
    private static readonly JsonSerializerOptions WebJson = new(JsonSerializerDefaults.Web);

    [Fact]
    public async Task ExplicitReviewIsPerOperationAndSurvivesRestart()
    {
        using var fixture = new Fixture();
        var journal = new OperationJournal(fixture.Config);
        var path = Path.Combine(fixture.Workspace, "Demo_Impl");
        const string firstJob = "review-first";
        const string secondJob = "review-second";
        var now = DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture);
        new JobStore(fixture.Config).Save(new[]
        {
            new StoredJob(firstJob, "RECLONE", "INTERRUPTED", now, now, now,
                new[] { new StoredJobItem("Demo", "IMPL", "Demo_Impl", "INTERRUPTED", now, now,
                    BridgeErrorCodes.ReconcileUnknown, "结果未知", null, null, null) },
                null, "tester", "request", SourceWorkspaceRoot: fixture.Workspace, PreserveOnRestart: true),
            new StoredJob(secondJob, "REPAIR", "INTERRUPTED", now, now, now,
                new[] { new StoredJobItem("Demo", "IMPL", "Demo_Impl", "INTERRUPTED", now, now,
                    BridgeErrorCodes.ReconcileUnknown, "结果未知", null, null, null) },
                null, "tester", "request", SourceWorkspaceRoot: fixture.Workspace, PreserveOnRestart: true)
        });
        var first = journal.Begin("RECLONE", "Demo", "IMPL", null, path, firstJob, firstJob + ":1")!;
        Assert.True(journal.MarkUnknown(first));
        var second = journal.Begin("REPAIR", "Demo", "IMPL", null, path, secondJob, secondJob + ":1")!;
        Assert.True(journal.MarkUnknown(second));

        var stamp = OldStamp();
        var original = fixture.Trash(stamp, "Demo_Impl");
        var repair = fixture.Trash(stamp, "Demo_Impl.repair-backup");
        var collision = fixture.Trash(stamp, "Demo_Impl-01234567");
        var unrelated = fixture.Trash(stamp, "Other_Impl");

        using (var snapshots = new SnapshotService(fixture.Config))
        using (var router = new HostCommandRouter(fixture.Config, snapshots))
        {
            await router.StartupRetention;
            Assert.True(File.Exists(original));
            Assert.True(File.Exists(repair));
            Assert.True(File.Exists(collision));
            Assert.False(File.Exists(unrelated));

            var page1 = await Page(router, 1, 0);
            var page2 = await Page(router, 1, 1);
            Assert.Equal(2, page1.GetProperty("total").GetInt32());
            Assert.Equal(1, page1.GetProperty("nextOffset").GetInt32());
            Assert.Equal(JsonValueKind.Null, page2.GetProperty("nextOffset").ValueKind);
            var ids = new[] { page1, page2 }
                .Select(page => page.GetProperty("items")[0].GetProperty("id").GetString()).ToArray();
            Assert.Contains(first.Id, ids);
            Assert.Contains(second.Id, ids);

            var missingConfirmation = await Call(router, "confirmBackupReview", new { id = first.Id });
            Assert.False(missingConfirmation.Ok);
            Assert.Equal(BridgeErrorCodes.ConfirmRequired, missingConfirmation.Error!.Code);
            var unknown = await Call(router, "confirmBackupReview", new { id = "not-a-review", confirm = true });
            Assert.False(unknown.Ok);
            Assert.Equal(BridgeErrorCodes.NotFound, unknown.Error!.Code);

            Assert.True((await Call(router, "clearNotifications", new { })).Ok);
            Assert.Equal(2, (await Page(router, 20, 0)).GetProperty("total").GetInt32());
            Assert.True((await Call(router, "confirmBackupReview", new { id = first.Id, confirm = true })).Ok);
            Assert.True((await Call(router, "cleanupRetention", new { })).Ok);
            Assert.True(File.Exists(original));
            Assert.True(File.Exists(repair));
            Assert.True(File.Exists(collision));
        }

        using (var snapshots = new SnapshotService(fixture.Config))
        using (var router = new HostCommandRouter(fixture.Config, snapshots))
        {
            await router.StartupRetention;
            var remaining = await Page(router, 20, 0);
            Assert.Equal(1, remaining.GetProperty("total").GetInt32());
            Assert.Equal(second.Id, remaining.GetProperty("items")[0].GetProperty("id").GetString());
            Assert.True(File.Exists(original));
            var confirmation = await Call(router, "confirmBackupReview", new { id = second.Id, confirm = true });
            Assert.True(confirmation.Ok, confirmation.Error?.Message);
            Assert.True(Data(confirmation).GetProperty("reviewed").GetBoolean());
            Assert.True((await Call(router, "cleanupRetention", new { })).Ok);
            Assert.False(File.Exists(original));
            Assert.False(File.Exists(repair));
            Assert.False(File.Exists(collision));
        }

        using var finalSnapshots = new SnapshotService(fixture.Config);
        using var finalRouter = new HostCommandRouter(fixture.Config, finalSnapshots);
        Assert.Equal(0, (await Page(finalRouter, 20, 0)).GetProperty("total").GetInt32());
    }

    [Theory]
    [InlineData("SYNC")]
    [InlineData("RESTORE_BACKUP")]
    [InlineData("CREATE")]
    public async Task KnownOperationProtectsItsRefsButNotAnotherRepository(string action)
    {
        using var fixture = new Fixture();
        var affected = fixture.Repository("Demo_Impl");
        var other = fixture.Repository("Other_Impl");
        var protectedRefs = fixture.CreateOldRefs(affected);
        var unrelatedRefs = fixture.CreateOldRefs(other);
        var journal = new OperationJournal(fixture.Config);
        var entry = journal.Begin(action, "Demo", "IMPL", null, affected)!;
        Assert.True(journal.MarkUnknown(entry));

        // The public ref-cleanup entry point must enforce the same policy.
        await new BackupRefService(fixture.Config).CleanupExpiredAsync(30);
        await fixture.Retention(journal).RunAsync(writeAudit: false);

        foreach (var reference in protectedRefs)
            Assert.True(HasRef(affected, reference), reference);
        foreach (var reference in unrelatedRefs)
            Assert.False(HasRef(other, reference), reference);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task TrashCleanupDoesNotTraverseRootOrStampJunction(bool linkTrashRoot)
    {
        if (!OperatingSystem.IsWindows()) return;
        using var fixture = new Fixture();
        var journal = new OperationJournal(fixture.Config);
        var entry = journal.Begin("DELETE", "Demo", "IMPL", null,
            Path.Combine(fixture.Workspace, "Demo_Impl"))!;
        Assert.True(journal.MarkUnknown(entry));

        var trash = Path.Combine(fixture.Workspace, ".trash");
        var stamp = OldStamp();
        var outside = Path.Combine(Path.GetDirectoryName(fixture.Workspace)!, "outside");
        var bucket = Path.Combine(outside, stamp);
        Directory.CreateDirectory(Path.Combine(bucket, "Demo_Impl"));
        Directory.CreateDirectory(Path.Combine(bucket, "Other_Impl"));
        var unrelated = Path.Combine(bucket, "Other_Impl", "important.txt");
        File.WriteAllText(unrelated, "outside workspace");
        if (!linkTrashRoot) Directory.CreateDirectory(trash);
        var link = linkTrashRoot ? trash : Path.Combine(trash, stamp);
        await CreateJunction(link, linkTrashRoot ? outside : bucket);
        try
        {
            var batch = new BatchOperationService(fixture.Config, new RepoActionService(config: fixture.Config),
                paths: new PathPolicy(fixture.Workspace));
            batch.CleanupTrash(30);
            Assert.True(File.Exists(unrelated));
        }
        finally
        {
            Directory.Delete(link);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task PendingCleanupDoesNotTraverseTrashOrPendingJunction(bool linkTrashRoot)
    {
        if (!OperatingSystem.IsWindows()) return;
        using var fixture = new Fixture();
        var trash = Path.Combine(fixture.Workspace, ".trash");
        var outside = Path.Combine(Path.GetDirectoryName(fixture.Workspace)!, "outside-pending");
        var outsidePending = linkTrashRoot ? Path.Combine(outside, ".pending") : outside;
        Directory.CreateDirectory(outsidePending);
        var unrelated = Path.Combine(outsidePending, "unrelated.json");
        File.WriteAllText(unrelated, "outside workspace");
        File.SetLastWriteTimeUtc(unrelated, DateTime.UtcNow.AddDays(-40));
        if (!linkTrashRoot) Directory.CreateDirectory(trash);
        var link = linkTrashRoot ? trash : Path.Combine(trash, ".pending");
        await CreateJunction(link, outside);
        try
        {
            await fixture.Retention(new OperationJournal(fixture.Config)).RunAsync(writeAudit: false);
            Assert.True(File.Exists(unrelated));
        }
        finally
        {
            Directory.Delete(link);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task PendingCleanupSkipsDirectoriesThatCannotBePinned(bool lockTrashRoot)
    {
        if (!OperatingSystem.IsWindows()) return;
        using var fixture = new Fixture();
        var trash = Path.Combine(fixture.Workspace, ".trash");
        var pending = Path.Combine(trash, ".pending");
        Directory.CreateDirectory(pending);
        var record = Path.Combine(pending, "old.json");
        File.WriteAllText(record, "pending");
        File.SetLastWriteTimeUtc(record, DateTime.UtcNow.AddDays(-40));
        const uint deleteAccess = 0x00010000;
        const uint shareAll = 1 | 2 | 4;
        const uint openExisting = 3;
        const uint backupSemantics = 0x02000000;
        using var competingHandle = OpenDirectoryForDelete(
            lockTrashRoot ? trash : pending, deleteAccess, shareAll, IntPtr.Zero,
            openExisting, backupSemantics, IntPtr.Zero);
        Assert.False(competingHandle.IsInvalid);

        await fixture.Retention(new OperationJournal(fixture.Config)).RunAsync(writeAudit: false);

        Assert.True(File.Exists(record));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TrashCleanupSkipsDirectoriesThatCannotBePinnedAgainstReplacement(bool lockRoot)
    {
        using var fixture = new Fixture();
        var stamp = OldStamp();
        var backup = fixture.Trash(stamp, "Unprotected_Impl");
        var trash = Path.Combine(fixture.Workspace, ".trash");
        var directory = lockRoot ? trash : Path.Combine(trash, stamp);
        const uint deleteAccess = 0x00010000;
        const uint shareAll = 1 | 2 | 4;
        const uint openExisting = 3;
        const uint backupSemantics = 0x02000000;
        using var competingHandle = OpenDirectoryForDelete(
            directory, deleteAccess, shareAll, IntPtr.Zero, openExisting, backupSemantics, IntPtr.Zero);
        Assert.False(competingHandle.IsInvalid);

        await fixture.Retention(new OperationJournal(fixture.Config)).RunAsync(writeAudit: false);

        Assert.True(File.Exists(backup), "cleanup traversed a directory that another process can replace");
    }

    [Fact]
    public async Task RepositoryJunctionCannotBypassBaselineProtection()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var fixture = new Fixture();
        var repo = fixture.Repository("Demo_Impl");
        var refs = fixture.CreateOldRefs(repo);
        var link = Path.Combine(fixture.Workspace, "Alias_Impl");
        await CreateJunction(link, repo);
        try
        {
            var journal = new OperationJournal(fixture.Config);
            var entry = journal.Begin("SYNC", "Demo", "IMPL", null, repo)!;
            Assert.True(journal.MarkUnknown(entry));

            await fixture.Retention(journal).RunAsync(writeAudit: false);

            Assert.All(refs, reference => Assert.True(HasRef(repo, reference), reference));
        }
        finally
        {
            Directory.Delete(link);
        }
    }

    [Fact]
    public async Task GitDirectoryJunctionCannotBypassProtectedRefs()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var fixture = new Fixture();
        var repo = fixture.Repository("Demo_Impl");
        var refs = fixture.CreateOldRefs(repo);
        var alias = Path.Combine(fixture.Workspace, "Alias_Impl");
        Directory.CreateDirectory(alias);
        var gitAlias = Path.Combine(alias, ".git");
        await CreateJunction(gitAlias, Path.Combine(repo, ".git"));
        try
        {
            var journal = new OperationJournal(fixture.Config);
            var entry = journal.Begin("SYNC", "Demo", "IMPL", null, repo)!;
            Assert.True(journal.MarkUnknown(entry));

            await fixture.Retention(journal).RunAsync(writeAudit: false);

            Assert.All(refs, reference => Assert.True(HasRef(repo, reference), reference));
        }
        finally
        {
            Directory.Delete(gitAlias);
        }
    }

    [Fact]
    public async Task UnreviewedPathThroughJunctionProtectsItsRealRepository()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var fixture = new Fixture();
        var repo = fixture.Repository("Real_Impl");
        var refs = fixture.CreateOldRefs(repo);
        var link = Path.Combine(fixture.Workspace, "Alias_Impl");
        await CreateJunction(link, repo);
        try
        {
            var journal = new OperationJournal(fixture.Config);
            var entry = journal.Begin("SYNC", null, "IMPL", null, link)!;
            Assert.True(journal.MarkUnknown(entry));

            await fixture.Retention(journal).RunAsync(writeAudit: false);

            Assert.All(refs, reference => Assert.True(HasRef(repo, reference), reference));
        }
        finally
        {
            Directory.Delete(link);
        }
    }

    [Fact]
    public async Task PreviousWorkspaceIdentityDoesNotBlockAnUnrelatedSameNamedRepository()
    {
        using var fixture = new Fixture();
        var current = fixture.Repository("Demo_Impl");
        var refs = fixture.CreateOldRefs(current);
        var backup = fixture.Trash(OldStamp(), "Demo_Impl");
        var previousRoot = Path.Combine(Path.GetDirectoryName(fixture.Workspace)!, "previous-workspace");
        Directory.CreateDirectory(previousRoot);
        TestGit.InitRepo(Path.Combine(previousRoot, "Demo_Impl"));
        var journal = new OperationJournal(fixture.Config);
        var entry = journal.Begin("DELETE", "Demo", "IMPL", null, Path.Combine(previousRoot, "Demo_Impl"))!;
        Assert.True(journal.MarkUnknown(entry));

        await fixture.Retention(journal).RunAsync(writeAudit: false);

        Assert.False(File.Exists(backup));
        Assert.All(refs, reference => Assert.False(HasRef(current, reference), reference));
    }

    [Fact]
    public async Task PreviousWorkspaceWorktreeStillProtectsSharedRefsOnly()
    {
        using var fixture = new Fixture();
        var owner = fixture.Repository("Owner_Impl");
        var sameName = fixture.Repository("Demo_Impl");
        var protectedRefs = fixture.CreateOldRefs(owner);
        var unrelatedRefs = fixture.CreateOldRefs(sameName);
        var previousRoot = Path.Combine(Path.GetDirectoryName(fixture.Workspace)!, "previous-workspace");
        Directory.CreateDirectory(previousRoot);
        var linked = Path.Combine(previousRoot, "Demo_Impl");
        TestGit.Run(owner, "worktree", "add", "-q", "-b", "fixture-foreign-worktree", linked);
        var journal = new OperationJournal(fixture.Config);
        var entry = journal.Begin("SYNC", "Demo", "IMPL", null, linked)!;
        Assert.True(journal.MarkUnknown(entry));

        await fixture.Retention(journal).RunAsync(writeAudit: false);

        Assert.All(protectedRefs, reference => Assert.True(HasRef(owner, reference), reference));
        Assert.All(unrelatedRefs, reference => Assert.False(HasRef(sameName, reference), reference));
    }

    [Fact]
    public async Task LinkedWorktreeProtectsSharedRefsWithoutBlockingUnrelatedRepo()
    {
        using var fixture = new Fixture();
        var owner = fixture.Repository("Owner_Impl");
        var linked = Path.Combine(fixture.Workspace, "Demo_Impl");
        TestGit.Run(owner, "worktree", "add", "-q", "-b", "fixture-worktree", linked);
        var other = fixture.Repository("Other_Impl");
        var protectedRefs = fixture.CreateOldRefs(owner);
        var unrelatedRefs = fixture.CreateOldRefs(other);
        var journal = new OperationJournal(fixture.Config);
        var entry = journal.Begin("SYNC", "Demo", "IMPL", null, linked)!;
        Assert.True(journal.MarkUnknown(entry));

        await fixture.Retention(journal).RunAsync(writeAudit: false);

        Assert.All(protectedRefs, reference => Assert.True(HasRef(owner, reference), reference));
        Assert.All(unrelatedRefs, reference => Assert.False(HasRef(other, reference), reference));
    }

    [Fact]
    public async Task WorkspaceAncestorJunctionPreservesPhysicalSharedRefs()
    {
        using var fixture = new Fixture();
        var owner = fixture.Repository("Owner_Impl");
        var linked = Path.Combine(fixture.Workspace, "Demo_Impl");
        TestGit.Run(owner, "worktree", "add", "-q", "-b", "fixture-aliased-worktree", linked);
        var other = fixture.Repository("Other_Impl");
        var protectedRefs = fixture.CreateOldRefs(owner);
        var unrelatedRefs = fixture.CreateOldRefs(other);
        var alias = Path.Combine(Path.GetDirectoryName(fixture.Workspace)!, "workspace-alias");
        await CreateJunction(alias, fixture.Workspace);
        try
        {
            var gitFile = Path.Combine(linked, ".git");
            var contents = File.ReadAllText(gitFile);
            var realPrefix = fixture.Workspace.Replace('\\', '/');
            var aliasPrefix = alias.Replace('\\', '/');
            Assert.Contains(realPrefix, contents, StringComparison.OrdinalIgnoreCase);
            File.SetAttributes(gitFile, FileAttributes.Normal);
            File.WriteAllText(gitFile, contents.Replace(realPrefix, aliasPrefix, StringComparison.OrdinalIgnoreCase));
            var journal = new OperationJournal(fixture.Config);
            var entry = journal.Begin("SYNC", "Demo", "IMPL", null, Path.Combine(alias, "Demo_Impl"))!;
            Assert.True(journal.MarkUnknown(entry));

            await fixture.Retention(journal).RunAsync(writeAudit: false);

            Assert.All(protectedRefs, reference => Assert.True(HasRef(owner, reference), reference));
            Assert.All(unrelatedRefs, reference => Assert.False(HasRef(other, reference), reference));
        }
        finally
        {
            Directory.Delete(alias);
        }
    }

    [Fact]
    public async Task MovedWorkspaceKeepsItsUnreviewedTrash()
    {
        using var fixture = new Fixture();
        var journal = new OperationJournal(fixture.Config);
        var oldPath = Path.Combine(fixture.Workspace, "Demo_Impl");
        var entry = journal.Begin("DELETE", "Demo", "IMPL", null, oldPath)!;
        Assert.True(journal.MarkUnknown(entry));
        var stamp = OldStamp();
        fixture.Trash(stamp, "Demo_Impl");
        fixture.Trash(stamp, "Other_Impl");
        var movedRoot = Path.Combine(Path.GetDirectoryName(fixture.Workspace)!, "moved-workspace");
        Directory.Move(fixture.Workspace, movedRoot);
        var config = fixture.Config with { WorkspaceRoot = movedRoot };

        await new RetentionService(config, new OperationAuditService(config), journal: journal)
            .RunAsync(writeAudit: false);

        Assert.True(File.Exists(Path.Combine(movedRoot, ".trash", stamp, "Demo_Impl", "important.txt")));
        Assert.False(File.Exists(Path.Combine(movedRoot, ".trash", stamp, "Other_Impl", "important.txt")));
    }

    [Fact]
    public async Task RenamedRepositoryWithMissingRecordedPathKeepsItsRefs()
    {
        using var fixture = new Fixture();
        var original = fixture.Repository("Demo_Impl");
        var refs = fixture.CreateOldRefs(original);
        var journal = new OperationJournal(fixture.Config);
        var entry = journal.Begin("SYNC", "Demo", "IMPL", null, original)!;
        Assert.True(journal.MarkUnknown(entry));
        var renamed = Path.Combine(fixture.Workspace, "Renamed_Impl");
        Directory.Move(original, renamed);

        await fixture.Retention(journal).RunAsync(writeAudit: false);

        Assert.All(refs, reference => Assert.True(HasRef(renamed, reference), reference));
    }

    [Fact]
    public async Task MovedWorktreeBackupProtectsItsOwnerSharedRefs()
    {
        using var fixture = new Fixture();
        var owner = fixture.Repository("Owner_Impl");
        var linked = Path.Combine(fixture.Workspace, "Demo_Impl");
        TestGit.Run(owner, "worktree", "add", "-q", "-b", "fixture-moved-worktree", linked);
        var other = fixture.Repository("Other_Impl");
        var protectedRefs = fixture.CreateOldRefs(owner);
        var unrelatedRefs = fixture.CreateOldRefs(other);
        var journal = new OperationJournal(fixture.Config);
        var entry = journal.Begin("DELETE", "Demo", "IMPL", null, linked)!;
        var stamp = Path.Combine(fixture.Workspace, ".trash", OldStamp());
        Directory.CreateDirectory(stamp);
        var moved = Path.Combine(stamp, "Demo_Impl");
        Directory.Move(linked, moved);
        Assert.True(journal.MarkUnknown(entry));

        await fixture.Retention(journal).RunAsync(writeAudit: false);

        Assert.True(Directory.Exists(moved));
        Assert.All(protectedRefs, reference => Assert.True(HasRef(owner, reference), reference));
        Assert.All(unrelatedRefs, reference => Assert.False(HasRef(other, reference), reference));
    }

    [Fact]
    public async Task MissingWorktreePathStillProtectsOwnerViaGitBacklink()
    {
        using var fixture = new Fixture();
        var owner = fixture.Repository("Owner_Impl");
        var linked = Path.Combine(fixture.Workspace, "Demo_Impl");
        TestGit.Run(owner, "worktree", "add", "-q", "-b", "fixture-missing-worktree", linked);
        var other = fixture.Repository("Other_Impl");
        var protectedRefs = fixture.CreateOldRefs(owner);
        var unrelatedRefs = fixture.CreateOldRefs(other);
        var journal = new OperationJournal(fixture.Config);
        var entry = journal.Begin("SYNC", "Demo", "IMPL", null, linked)!;
        Directory.Move(linked, Path.Combine(fixture.Workspace, ".moved-worktree"));
        Assert.True(journal.MarkUnknown(entry));

        await fixture.Retention(journal).RunAsync(writeAudit: false);

        Assert.All(protectedRefs, reference => Assert.True(HasRef(owner, reference), reference));
        Assert.All(unrelatedRefs, reference => Assert.False(HasRef(other, reference), reference));
    }

    [Fact]
    public async Task LegacyJobIdentityProtectsWorktreeOwnerWithoutLocalPath()
    {
        using var fixture = new Fixture();
        const string jobId = "legacy-worktree";
        var now = DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture);
        new JobStore(fixture.Config).Save(new[]
        {
            new StoredJob(jobId, "SYNC", "INTERRUPTED", now, now, now,
                new[] { new StoredJobItem("Demo", "IMPL", "Demo_Impl", "INTERRUPTED", now, now,
                    BridgeErrorCodes.ReconcileUnknown, "结果未知", null, null, null) },
                null, "tester", "request", SourceWorkspaceRoot: fixture.Workspace, PreserveOnRestart: true)
        });
        var owner = fixture.Repository("Owner_Impl");
        var linked = Path.Combine(fixture.Workspace, "Demo_Impl");
        TestGit.Run(owner, "worktree", "add", "-q", "-b", "fixture-legacy-worktree", linked);
        var other = fixture.Repository("Other_Impl");
        var protectedRefs = fixture.CreateOldRefs(owner);
        var unrelatedRefs = fixture.CreateOldRefs(other);
        var journal = new OperationJournal(fixture.Config);
        var entry = journal.Begin("SYNC", "Demo", "IMPL", null, jobId: jobId, jobItemId: jobId + ":1")!;
        Assert.True(journal.MarkUnknown(entry));

        await fixture.Retention(journal).RunAsync(writeAudit: false);

        Assert.All(protectedRefs, reference => Assert.True(HasRef(owner, reference), reference));
        Assert.All(unrelatedRefs, reference => Assert.False(HasRef(other, reference), reference));
    }

    [Fact]
    public async Task UnknownLegacyAssociationProtectsTrashAndEveryKindOfRef()
    {
        using var fixture = new Fixture();
        var repo = fixture.Repository("Other_Impl");
        var refs = fixture.CreateOldRefs(repo);
        var backup = fixture.Trash(OldStamp(), "Other_Impl");
        var journal = new OperationJournal(fixture.Config);
        var entry = journal.Begin("RECLONE", null, null, null)!;
        Assert.True(journal.MarkUnknown(entry));

        await fixture.Retention(journal).RunAsync(writeAudit: false);
        Assert.True(File.Exists(backup));
        Assert.All(refs, reference => Assert.True(HasRef(repo, reference), reference));

        using var snapshots = new SnapshotService(fixture.Config);
        using var router = new HostCommandRouter(fixture.Config, snapshots);
        var page = await Page(router, 10, 0);
        Assert.Equal(entry.Id, page.GetProperty("items")[0].GetProperty("id").GetString());
        Assert.True((await Call(router, "confirmBackupReview", new { id = entry.Id, confirm = true })).Ok);
        Assert.True((await Call(router, "cleanupRetention", new { })).Ok);
        Assert.False(File.Exists(backup));
        Assert.All(refs, reference => Assert.False(HasRef(repo, reference), reference));
    }

    [Fact]
    public async Task FailedLegacyUnknownActionRequiresReviewBeforeCleanup()
    {
        using var fixture = new Fixture();
        var journal = new OperationJournal(fixture.Config);
        var entry = journal.Begin(null, null, null, null)!;
        Assert.True(journal.Fail(entry, BridgeErrorCodes.GitFailed));
        var backup = fixture.Trash(OldStamp(), "Demo_Impl");

        using var snapshots = new SnapshotService(fixture.Config);
        using var router = new HostCommandRouter(fixture.Config, snapshots);
        await router.StartupRetention;
        Assert.True(File.Exists(backup));
        Assert.Equal(entry.Id, (await Page(router, 20, 0)).GetProperty("items")[0].GetProperty("id").GetString());
        Assert.True((await Call(router, "confirmBackupReview", new { id = entry.Id, confirm = true })).Ok);
        Assert.True((await Call(router, "cleanupRetention", new { })).Ok);
        Assert.False(File.Exists(backup));
    }

    [Fact]
    public async Task KnownPreviousJournalPathIsNotRebasedToCurrentWorkspace()
    {
        using var fixture = new Fixture();
        var current = fixture.Repository("Demo_Impl");
        var refs = fixture.CreateOldRefs(current);
        const string jobId = "legacy-previous-path";
        var now = DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture);
        new JobStore(fixture.Config).Save(new[]
        {
            new StoredJob(jobId, "SYNC", "INTERRUPTED", now, now, now,
                new[] { new StoredJobItem("Demo", "IMPL", "Demo_Impl", "INTERRUPTED", now, now,
                    BridgeErrorCodes.ReconcileUnknown, "结果未知", null, null, null) },
                null, "tester", "request", PreserveOnRestart: true)
        });
        var previousRoot = Path.Combine(Path.GetDirectoryName(fixture.Workspace)!, "previous-workspace");
        Directory.CreateDirectory(previousRoot);
        TestGit.InitRepo(Path.Combine(previousRoot, "Demo_Impl"));
        var journal = new OperationJournal(fixture.Config);
        var entry = journal.Begin("SYNC", "Demo", "IMPL", null, Path.Combine(previousRoot, "Demo_Impl"),
            jobId, jobId + ":1")!;
        Assert.True(journal.MarkUnknown(entry));

        await fixture.Retention(journal).RunAsync(writeAudit: false);

        Assert.All(refs, reference => Assert.False(HasRef(current, reference), reference));
    }

    [Fact]
    public async Task LegacyComponentWithoutRepositoryAssociationProtectsNonstandardNames()
    {
        using var fixture = new Fixture();
        var repo = fixture.Repository("UnrelatedLookingName");
        var refs = fixture.CreateOldRefs(repo);
        var backup = fixture.Trash(OldStamp(), "UnrelatedLookingName");
        var journal = new OperationJournal(fixture.Config);
        var entry = journal.Begin("SYNC", "Demo", "IMPL", null)!;
        Assert.True(journal.MarkUnknown(entry));

        await fixture.Retention(journal).RunAsync(writeAudit: false);

        Assert.True(File.Exists(backup));
        Assert.All(refs, reference => Assert.True(HasRef(repo, reference), reference));
    }

    [Fact]
    public async Task LegacyJobWithoutWorkspaceRootProtectsPossibleForeignWorktreeRefs()
    {
        using var fixture = new Fixture();
        var owner = fixture.Repository("Owner_Impl");
        var linkedRoot = Path.Combine(Path.GetDirectoryName(fixture.Workspace)!, "previous-workspace");
        Directory.CreateDirectory(linkedRoot);
        var linked = Path.Combine(linkedRoot, "Demo_Impl");
        TestGit.Run(owner, "worktree", "add", "-q", "-b", "fixture-unknown-origin", linked);
        var refs = fixture.CreateOldRefs(owner);
        var now = DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture);
        new JobStore(fixture.Config).Save(new[]
        {
            new StoredJob("legacy-unknown-workspace", "SYNC", "INTERRUPTED", now, now, now,
                new[] { new StoredJobItem("Demo", "IMPL", "Demo_Impl", "INTERRUPTED", now, now,
                    BridgeErrorCodes.ReconcileUnknown, "结果未知", null, null, null) },
                null, "tester", "request", PreserveOnRestart: true)
        });

        await fixture.Retention(new OperationJournal(fixture.Config)).RunAsync(writeAudit: false);

        Assert.All(refs, reference => Assert.True(HasRef(owner, reference), reference));
    }

    [Theory]
    [InlineData("RECLONE", "RemoteAlias_Impl")]
    [InlineData("REPAIR", "RemoteAlias_Impl.repair-backup")]
    public async Task LegacyTrashOperationWithoutJobNameProtectsPossibleAlias(string action, string backupName)
    {
        using var fixture = new Fixture();
        var backup = fixture.Trash(OldStamp(), backupName);
        var journal = new OperationJournal(fixture.Config);
        var entry = journal.Begin(action, "Demo", "IMPL", null,
            Path.Combine(fixture.Workspace, "Demo_Impl"))!;
        Assert.True(journal.MarkUnknown(entry));

        await fixture.Retention(journal).RunAsync(writeAudit: false);

        Assert.True(File.Exists(backup));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task UnrecognizedLegacyActionCannotAssumeTrashNaming(bool hasJobAssociation)
    {
        using var fixture = new Fixture();
        var backup = fixture.Trash(OldStamp(), "UnknownAlias_Impl");
        var journal = new OperationJournal(fixture.Config);
        const string jobId = "unknown-action-job";
        if (hasJobAssociation)
        {
            var now = DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture);
            new JobStore(fixture.Config).Save(new[]
            {
                new StoredJob(jobId, "LEGACY_ACTION", "INTERRUPTED", now, now, now,
                    new[] { new StoredJobItem("Demo", "IMPL", "Demo_Impl", "INTERRUPTED", now, now,
                        BridgeErrorCodes.ReconcileUnknown, "结果未知", null, null, null) },
                    null, "tester", "request", SourceWorkspaceRoot: fixture.Workspace, PreserveOnRestart: true)
            });
        }
        var entry = journal.Begin("LEGACY_ACTION", "Demo", "IMPL", null,
            Path.Combine(fixture.Workspace, "Demo_Impl"), hasJobAssociation ? jobId : null,
            hasJobAssociation ? jobId + ":1" : null)!;
        Assert.True(journal.MarkUnknown(entry));

        await fixture.Retention(journal).RunAsync(writeAudit: false);

        Assert.True(File.Exists(backup));
    }

    [Theory]
    [InlineData("FETCH")]
    [InlineData("PUSH")]
    [InlineData("CLONE")]
    public async Task UnknownNonBackupOperationDoesNotBlockBackupRetention(string action)
    {
        using var fixture = new Fixture();
        var repo = fixture.Repository("Demo_Impl");
        var refs = fixture.CreateOldRefs(repo);
        var backup = fixture.Trash(OldStamp(), "Demo_Impl");
        var journal = new OperationJournal(fixture.Config);
        var entry = journal.Begin(action, null, null, null)!;
        Assert.True(journal.MarkUnknown(entry));

        using var snapshots = new SnapshotService(fixture.Config);
        using var router = new HostCommandRouter(fixture.Config, snapshots);
        await router.StartupRetention;

        Assert.False(File.Exists(backup));
        Assert.All(refs, reference => Assert.False(HasRef(repo, reference), reference));
        Assert.Equal(0, (await Page(router, 20, 0)).GetProperty("total").GetInt32());
    }

    [Fact]
    public async Task LegacyInterruptedJobRemainsProtectedAfterNotificationClearAndRetry()
    {
        using var fixture = new Fixture();
        const string jobId = "legacy-interrupted";
        var now = DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture);
        new JobStore(fixture.Config).Save(new[]
        {
            new StoredJob(jobId, "DELETE", "INTERRUPTED", now, now, now,
                new[] { new StoredJobItem("Demo", "IMPL", "Demo_Impl", "INTERRUPTED", now, now,
                    BridgeErrorCodes.ReconcileUnknown, "结果未知", null, null, null) },
                new StoredJobArguments(null, null, null, true, true, false, false, false, false, null),
                "tester", "request", SourceWorkspaceRoot: fixture.Workspace, PreserveOnRestart: true)
        });
        var backup = fixture.Trash(OldStamp(), "Demo_Impl");
        using var snapshots = new SnapshotService(fixture.Config);
        using var router = new HostCommandRouter(fixture.Config, snapshots);
        await router.StartupRetention;
        Assert.True(File.Exists(backup));
        var page = await Page(router, 20, 0);
        var review = Assert.Single(page.GetProperty("items").EnumerateArray(),
            item => item.GetProperty("jobId").GetString() == jobId);
        var id = review.GetProperty("id").GetString()!;

        Assert.True((await Call(router, "clearNotifications", new { })).Ok);
        Assert.True((await Call(router, "retryFailed", new { jobId, confirmUnknown = true })).Ok);
        Assert.True((await Call(router, "cleanupRetention", new { })).Ok);
        Assert.True(File.Exists(backup));
        Assert.Equal(id, (await Page(router, 20, 0)).GetProperty("items")[0].GetProperty("id").GetString());
        Assert.True((await Call(router, "confirmBackupReview", new { id, confirm = true })).Ok);
        Assert.True((await Call(router, "cleanupRetention", new { })).Ok);
        Assert.False(File.Exists(backup));
    }

    [Fact]
    public async Task LegacyPendingRestoreMayHaveExecutedBeforeRestart()
    {
        using var fixture = new Fixture();
        const string jobId = "legacy-pending-restore";
        var now = DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture);
        new JobStore(fixture.Config).Save(new[]
        {
            new StoredJob(jobId, "RESTORE", "RUNNING", now, now, null,
                new[] { new StoredJobItem("Demo", "IMPL", "Demo_Impl", "PENDING", null, null,
                    null, null, null, null, null) },
                null, "tester", "request")
        });
        var backup = fixture.Trash(OldStamp(), "Demo_Impl");

        using var snapshots = new SnapshotService(fixture.Config);
        using var router = new HostCommandRouter(fixture.Config, snapshots);
        await router.StartupRetention;

        Assert.True(File.Exists(backup));
        var review = Assert.Single((await Page(router, 20, 0)).GetProperty("items").EnumerateArray());
        Assert.Equal(jobId, review.GetProperty("jobId").GetString());
        Assert.True((await Call(router, "confirmBackupReview", new
        {
            id = review.GetProperty("id").GetString(),
            confirm = true
        })).Ok);
        Assert.True((await Call(router, "cleanupRetention", new { })).Ok);
        Assert.False(File.Exists(backup));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RestoreKeepsVerifiedRefUntilItIsRegisteredOrFinished(bool withJournal)
    {
        using var fixture = new Fixture();
        var repo = fixture.Repository("Demo_Impl");
        var reference = fixture.CreateOldRefs(repo)[0];
        var journal = new OperationJournal(fixture.Config);
        var git = new PausingRestoreVerificationGit(reference);
        var restore = new BackupRefService(fixture.Config, git, withJournal ? journal : null)
            .RestoreAsync(repo, "IMPL", reference);
        Task<int>? cleanup = null;
        var remained = false;
        try
        {
            await git.Verified.Task.WaitAsync(TimeSpan.FromSeconds(10));
            cleanup = new BackupRefService(fixture.Config).CleanupExpiredAsync(30);
            await Task.WhenAny(cleanup, Task.Delay(TimeSpan.FromSeconds(2)));
            remained = HasRef(repo, reference);
        }
        finally
        {
            git.Release.TrySetResult();
        }

        var (result, error) = await restore.WaitAsync(TimeSpan.FromSeconds(20));
        if (cleanup is not null) await cleanup.WaitAsync(TimeSpan.FromSeconds(20));
        Assert.True(remained, "cleanup deleted the ref after restore had validated it");
        Assert.NotNull(result);
        Assert.Null(error);
    }

    [Fact]
    public async Task RetentionGuardWaitReturnsAsynchronouslyAndHonorsCancellation()
    {
        using var fixture = new Fixture();
        var journal = new OperationJournal(fixture.Config);
        using var cancellation = new CancellationTokenSource();
        var guard = await journal.AcquireBackupGuardAsync(CancellationToken.None);
        var invoked = new TaskCompletionSource<Task<RetentionCleanupDto>>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var caller = new Thread(() =>
        {
            try
            {
                invoked.SetResult(fixture.Retention(journal).RunAsync(
                    writeAudit: false, cancellationToken: cancellation.Token));
            }
            catch (Exception ex) { invoked.SetException(ex); }
        });
        var returnedWhileLocked = false;
        try
        {
            caller.Start();
            returnedWhileLocked = await Task.WhenAny(invoked.Task, Task.Delay(TimeSpan.FromSeconds(2))) == invoked.Task;
            cancellation.Cancel();
            if (returnedWhileLocked)
                await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
                    await (await invoked.Task).WaitAsync(TimeSpan.FromSeconds(5)));
        }
        finally
        {
            guard.Dispose();
        }

        Assert.True(caller.Join(TimeSpan.FromSeconds(10)));
        if (!returnedWhileLocked)
            await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
                await (await invoked.Task).WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.True(returnedWhileLocked, "RunAsync blocked its caller while waiting for the backup guard");
    }

    [Fact]
    public async Task FailedClosureWithVisibleDoneStillRequiresReviewAfterRestart()
    {
        using var fixture = new Fixture();
        var path = Path.Combine(fixture.Workspace, "Demo_Impl");
        var journal = new OperationJournal(fixture.Config);
        var entry = journal.Begin("RECLONE", "Demo", "IMPL", null, path)!;
        var backup = fixture.Trash(OldStamp(), "Demo_Impl");
        using (var locked = new FileStream(journal.FilePath, FileMode.Open, FileAccess.Read, FileShare.Read))
            Assert.False(journal.Complete(entry, null));

        // A failed flush can leave a readable terminal row without making it durable.
        File.AppendAllText(journal.FilePath,
            JsonSerializer.Serialize(entry with { Status = OperationJournal.StatusDone }, WebJson) + "\n");

        using var snapshots = new SnapshotService(fixture.Config);
        using var router = new HostCommandRouter(fixture.Config, snapshots);
        await router.StartupRetention;
        Assert.True(File.Exists(backup));
        var review = Assert.Single((await Page(router, 20, 0)).GetProperty("items").EnumerateArray());
        Assert.Equal(entry.Id, review.GetProperty("id").GetString());
        Assert.True((await Call(router, "confirmBackupReview", new { id = entry.Id, confirm = true })).Ok);
        Assert.True((await Call(router, "cleanupRetention", new { })).Ok);
        Assert.False(File.Exists(backup));
    }

    [Fact]
    public async Task FailedIntegrityCommitAfterDoneRequiresReviewAfterRestart()
    {
        using var fixture = new Fixture();
        var journal = new OperationJournal(fixture.Config);
        var entry = journal.Begin("DELETE", "Demo", "IMPL", null,
            Path.Combine(fixture.Workspace, "Demo_Impl"))!;
        var backup = fixture.Trash(OldStamp(), "Demo_Impl");
        using (var locked = new FileStream(journal.FilePath + ".present",
                   FileMode.Open, FileAccess.Read, FileShare.Read))
            Assert.False(journal.Complete(entry, null));
        Assert.Contains("\"status\":\"DONE\"", File.ReadAllText(journal.FilePath), StringComparison.Ordinal);

        using var snapshots = new SnapshotService(fixture.Config);
        using var router = new HostCommandRouter(fixture.Config, snapshots);
        await router.StartupRetention;
        Assert.True(File.Exists(backup));
        var review = Assert.Single((await Page(router, 20, 0)).GetProperty("items").EnumerateArray());
        Assert.Equal(entry.Id, review.GetProperty("id").GetString());
    }

    [Fact]
    public void SuccessfulCompletionCannotBeRegisteredFromMixedSnapshots() =>
        VerifySuccessfulCompletionCannotBeRegisteredFromMixedSnapshots();

    private static void VerifySuccessfulCompletionCannotBeRegisteredFromMixedSnapshots()
    {
        using var fixture = new Fixture();
        const string jobId = "snapshot-race";
        var now = DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture);
        var item = new StoredJobItem("Demo", "IMPL", "Demo_Impl", "RUNNING", now, null,
            null, null, null, null, null);
        var job = new StoredJob(jobId, "RECLONE", "RUNNING", now, now, null,
            new[] { item }, null, "tester", "request", SourceWorkspaceRoot: fixture.Workspace);
        var store = new JobStore(fixture.Config);
        store.Save(new[] { job });
        var journal = new OperationJournal(fixture.Config);
        var entry = journal.Begin("RECLONE", "Demo", "IMPL", null,
            Path.Combine(fixture.Workspace, "Demo_Impl"), jobId, jobId + ":1")!;
        var reviews = new BackupReviewService(fixture.Config, journal);
        var jobLock = typeof(JobStore).GetField("_sync",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.GetValue(store)!;
        using var entered = new ManualResetEventSlim();
        var read = new TaskCompletionSource<IReadOnlyList<BackupReviewDto>>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var reader = new Thread(() =>
        {
            try
            {
                entered.Set();
                read.SetResult(reviews.GetReviewsAsync(CancellationToken.None).GetAwaiter().GetResult());
            }
            catch (Exception ex) { read.SetException(ex); }
        });
        Task<bool>? complete = null;
        Monitor.Enter(jobLock);
        try
        {
            reader.Start();
            Assert.True(entered.Wait(TimeSpan.FromSeconds(5)));
            Assert.True(SpinWait.SpinUntil(
                () => (reader.ThreadState & System.Threading.ThreadState.WaitSleepJoin) != 0,
                TimeSpan.FromSeconds(5)), "review snapshot did not reach the locked job store");
            store.Save(new[]
            {
                job with { State = "SUCCESS", FinishedAt = now,
                    Items = new[] { item with { State = "OK", FinishedAt = now } } }
            });
            complete = Task.Run(() => journal.Complete(entry, null));
            _ = complete.Wait(TimeSpan.FromSeconds(1));
        }
        finally
        {
            Monitor.Exit(jobLock);
        }

        Assert.NotNull(complete);
        Assert.True(complete!.GetAwaiter().GetResult());
        Assert.True(reader.Join(TimeSpan.FromSeconds(10)));
        Assert.Empty(read.Task.GetAwaiter().GetResult());
        Assert.Empty(reviews.GetReviewsAsync(CancellationToken.None).GetAwaiter().GetResult());
    }

    [Fact]
    public async Task FailedLegacyRepairIsNotDiscardedByOrdinaryJobHistoryLimit()
    {
        using var fixture = new Fixture();
        const string jobId = "old-failed-repair";
        var now = DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture);
        var jobs = new List<StoredJob>
        {
            new(jobId, "REPAIR", "FAILED", now, now, now,
                new[] { new StoredJobItem("Demo", "IMPL", "Demo_Impl", "FAILED", now, now,
                    BridgeErrorCodes.RepairFailed, "结果待核对", null, null, null) },
                null, "tester", "request", SourceWorkspaceRoot: fixture.Workspace)
        };
        for (var index = 0; index < JobStore.MaxJobs; index++)
            jobs.Add(new StoredJob("ordinary-" + index, "FETCH", "SUCCESS", now, now, now,
                Array.Empty<StoredJobItem>(), null, "tester", "request"));
        new JobStore(fixture.Config).Save(jobs);
        var backup = fixture.Trash(OldStamp(), "Demo_Impl.repair-backup");

        using var snapshots = new SnapshotService(fixture.Config);
        using var router = new HostCommandRouter(fixture.Config, snapshots);
        await router.StartupRetention;

        Assert.True(File.Exists(backup));
        Assert.Contains((await Page(router, 20, 0)).GetProperty("items").EnumerateArray(),
            item => item.GetProperty("jobId").GetString() == jobId);
    }

    [Fact]
    public async Task LegacyReviewSurvivesRemovalOfJobHistory()
    {
        using var fixture = new Fixture();
        const string jobId = "legacy-disappeared";
        var now = DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture);
        var store = new JobStore(fixture.Config);
        store.Save(new[]
        {
            new StoredJob(jobId, "DELETE", "INTERRUPTED", now, now, now,
                new[] { new StoredJobItem("Demo", "IMPL", "Demo_Impl", "INTERRUPTED", now, now,
                    BridgeErrorCodes.ReconcileUnknown, "结果未知", null, null, null) },
                null, "tester", "request", SourceWorkspaceRoot: fixture.Workspace, PreserveOnRestart: true)
        });
        var backup = fixture.Trash(OldStamp(), "Demo_Impl");
        string id;
        using (var snapshots = new SnapshotService(fixture.Config))
        using (var router = new HostCommandRouter(fixture.Config, snapshots))
        {
            await router.StartupRetention;
            id = (await Page(router, 20, 0)).GetProperty("items")[0].GetProperty("id").GetString()!;
        }

        store.Save(Array.Empty<StoredJob>());
        using var snapshotsAfterRestart = new SnapshotService(fixture.Config);
        using var restarted = new HostCommandRouter(fixture.Config, snapshotsAfterRestart);
        await restarted.StartupRetention;
        Assert.True(File.Exists(backup));
        Assert.Equal(id, (await Page(restarted, 20, 0)).GetProperty("items")[0].GetProperty("id").GetString());
        Assert.True((await Call(restarted, "confirmBackupReview", new { id, confirm = true })).Ok);
        Assert.True((await Call(restarted, "cleanupRetention", new { })).Ok);
        Assert.False(File.Exists(backup));
    }

    [Fact]
    public async Task TruncatedLegacyReviewRegistryCannotReleaseBackup()
    {
        using var fixture = new Fixture();
        const string jobId = "legacy-truncated-review";
        var now = DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture);
        var store = new JobStore(fixture.Config);
        store.Save(new[]
        {
            new StoredJob(jobId, "DELETE", "INTERRUPTED", now, now, now,
                new[] { new StoredJobItem("Demo", "IMPL", "Demo_Impl", "INTERRUPTED", now, now,
                    BridgeErrorCodes.ReconcileUnknown, "结果未知", null, null, null) },
                null, "tester", "request", SourceWorkspaceRoot: fixture.Workspace, PreserveOnRestart: true)
        });
        var backup = fixture.Trash(OldStamp(), "Demo_Impl");
        using var snapshots = new SnapshotService(fixture.Config);
        using var router = new HostCommandRouter(fixture.Config, snapshots);
        await router.StartupRetention;
        Assert.Equal(1, (await Page(router, 20, 0)).GetProperty("total").GetInt32());
        store.Save(Array.Empty<StoredJob>());
        var journal = new OperationJournal(fixture.Config);
        File.WriteAllText(Path.Combine(journal.DirectoryPath, "backup-reviews", "pending.json"), "[]");

        Assert.False((await Call(router, "cleanupRetention", new { })).Ok);
        Assert.True(File.Exists(backup));
    }

    [Fact]
    public async Task JobRepoNameProtectsTrashWhenItDiffersFromLocalDirectory()
    {
        using var fixture = new Fixture();
        const string jobId = "renamed-repository";
        const string repoName = "RemoteAlias_Impl";
        var now = DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture);
        new JobStore(fixture.Config).Save(new[]
        {
            new StoredJob(jobId, "RECLONE", "INTERRUPTED", now, now, now,
                new[] { new StoredJobItem("Demo", "IMPL", repoName, "INTERRUPTED", now, now,
                    BridgeErrorCodes.ReconcileUnknown, "结果未知", null, null, null) },
                null, "tester", "request", SourceWorkspaceRoot: fixture.Workspace, PreserveOnRestart: true)
        });
        var journal = new OperationJournal(fixture.Config);
        var entry = journal.Begin("RECLONE", "Demo", "IMPL", null,
            Path.Combine(fixture.Workspace, "Demo_Impl"), jobId, jobId + ":1")!;
        Assert.True(journal.MarkUnknown(entry));
        var backup = fixture.Trash(OldStamp(), repoName);
        var unrelated = fixture.Trash(OldStamp(), "Other_Impl");

        using var snapshots = new SnapshotService(fixture.Config);
        using var router = new HostCommandRouter(fixture.Config, snapshots);
        await router.StartupRetention;
        Assert.True(File.Exists(backup));
        Assert.False(File.Exists(unrelated));
        Assert.True((await Call(router, "confirmBackupReview", new { id = entry.Id, confirm = true })).Ok);
        Assert.True((await Call(router, "cleanupRetention", new { })).Ok);
        Assert.False(File.Exists(backup));
    }

    [Fact]
    public async Task MissingLegacyReviewRegistryFailsClosed()
    {
        using var fixture = new Fixture();
        const string jobId = "legacy-registry";
        var now = DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture);
        var store = new JobStore(fixture.Config);
        store.Save(new[]
        {
            new StoredJob(jobId, "DELETE", "INTERRUPTED", now, now, now,
                new[] { new StoredJobItem("Demo", "IMPL", "Demo_Impl", "INTERRUPTED", now, now,
                    BridgeErrorCodes.ReconcileUnknown, "结果未知", null, null, null) },
                null, "tester", "request", SourceWorkspaceRoot: fixture.Workspace, PreserveOnRestart: true)
        });
        var backup = fixture.Trash(OldStamp(), "Demo_Impl");
        using var snapshots = new SnapshotService(fixture.Config);
        using var router = new HostCommandRouter(fixture.Config, snapshots);
        await router.StartupRetention;
        var journal = new OperationJournal(fixture.Config);
        store.Save(Array.Empty<StoredJob>());
        File.Delete(Path.Combine(journal.DirectoryPath, "backup-reviews", "pending.json"));

        Assert.False((await Call(router, "getBackupReviews", new { })).Ok);
        Assert.False((await Call(router, "cleanupRetention", new { })).Ok);
        Assert.True(File.Exists(backup));
    }

    [Fact]
    public async Task ExistingLegacyRegistryRestoresItsPresenceMarker()
    {
        using var fixture = new Fixture();
        const string jobId = "legacy-marker";
        var now = DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture);
        var store = new JobStore(fixture.Config);
        store.Save(new[]
        {
            new StoredJob(jobId, "DELETE", "INTERRUPTED", now, now, now,
                new[] { new StoredJobItem("Demo", "IMPL", "Demo_Impl", "INTERRUPTED", now, now,
                    BridgeErrorCodes.ReconcileUnknown, "结果未知", null, null, null) },
                null, "tester", "request", SourceWorkspaceRoot: fixture.Workspace, PreserveOnRestart: true)
        });
        var backup = fixture.Trash(OldStamp(), "Demo_Impl");
        using var snapshots = new SnapshotService(fixture.Config);
        using var router = new HostCommandRouter(fixture.Config, snapshots);
        await router.StartupRetention;
        var journal = new OperationJournal(fixture.Config);
        var marker = Path.Combine(journal.DirectoryPath, "backup-reviews.present");
        File.Delete(marker);
        File.Delete(marker + ".integrity-required");

        Assert.Equal(1, (await Page(router, 20, 0)).GetProperty("total").GetInt32());
        Assert.True(File.Exists(marker));
        store.Save(Array.Empty<StoredJob>());
        File.Delete(Path.Combine(journal.DirectoryPath, "backup-reviews", "pending.json"));
        Assert.False((await Call(router, "cleanupRetention", new { })).Ok);
        Assert.True(File.Exists(backup));
    }

    [Fact]
    public async Task UnreadableJobHistoryDoesNotPermitBackupCleanup()
    {
        using var fixture = new Fixture();
        using var snapshots = new SnapshotService(fixture.Config);
        using var router = new HostCommandRouter(fixture.Config, snapshots);
        await router.StartupRetention;
        var backup = fixture.Trash(OldStamp(), "Demo_Impl");
        var store = new JobStore(fixture.Config);
        Directory.CreateDirectory(store.DirectoryPath);
        File.WriteAllText(store.FilePath, "{broken");

        Assert.False((await Call(router, "getBackupReviews", new { })).Ok);
        Assert.False((await Call(router, "cleanupRetention", new { })).Ok);
        Assert.True(File.Exists(backup));
    }

    [Theory]
    [InlineData("REPAIR", BridgeErrorCodes.RepairFailed)]
    [InlineData("RECLONE", BridgeErrorCodes.RecloneFailed)]
    public async Task FailedRepairOrRecloneWithPossibleBackupRequiresReview(string action, string errorCode)
    {
        using var fixture = new Fixture();
        var path = Path.Combine(fixture.Workspace, "Demo_Impl");
        var backup = fixture.Trash(OldStamp(), action == "REPAIR" ? "Demo_Impl.repair-backup" : "Demo_Impl");
        var journal = new OperationJournal(fixture.Config);
        var entry = journal.Begin(action, "Demo", "IMPL", null, path)!;
        Assert.True(journal.Fail(entry, errorCode));

        using var snapshots = new SnapshotService(fixture.Config);
        using var router = new HostCommandRouter(fixture.Config, snapshots);
        await router.StartupRetention;
        Assert.True(File.Exists(backup));
        var page = await Page(router, 20, 0);
        Assert.Contains(page.GetProperty("items").EnumerateArray(),
            item => item.GetProperty("id").GetString() == entry.Id);
        Assert.True((await Call(router, "confirmBackupReview", new { id = entry.Id, confirm = true })).Ok);
        Assert.True((await Call(router, "cleanupRetention", new { })).Ok);
        Assert.False(File.Exists(backup));
    }

    [Theory]
    [InlineData("SYNC")]
    [InlineData("RESTORE_BACKUP")]
    [InlineData("CREATE")]
    public async Task FailedOperationWithPossibleRefRequiresExplicitReview(string action)
    {
        using var fixture = new Fixture();
        var repo = fixture.Repository("Demo_Impl");
        var refs = fixture.CreateOldRefs(repo);
        var journal = new OperationJournal(fixture.Config);
        var entry = journal.Begin(action, "Demo", "IMPL", null, repo)!;
        Assert.True(journal.Fail(entry, BridgeErrorCodes.GitFailed));

        using var snapshots = new SnapshotService(fixture.Config);
        using var router = new HostCommandRouter(fixture.Config, snapshots);
        await router.StartupRetention;
        Assert.All(refs, reference => Assert.True(HasRef(repo, reference), reference));
        Assert.Contains((await Page(router, 20, 0)).GetProperty("items").EnumerateArray(),
            item => item.GetProperty("id").GetString() == entry.Id);
        Assert.True((await Call(router, "confirmBackupReview", new { id = entry.Id, confirm = true })).Ok);
        Assert.True((await Call(router, "cleanupRetention", new { })).Ok);
        Assert.All(refs, reference => Assert.False(HasRef(repo, reference), reference));
    }

    [Fact]
    public void DirectTrashCleanupCannotBypassPendingReview()
    {
        using var fixture = new Fixture();
        var journal = new OperationJournal(fixture.Config);
        var entry = journal.Begin("DELETE", "Demo", "IMPL", null,
            Path.Combine(fixture.Workspace, "Demo_Impl"))!;
        Assert.True(journal.MarkUnknown(entry));
        var protectedFile = fixture.Trash(OldStamp(), "Demo_Impl");
        var unrelated = fixture.Trash(OldStamp(), "Other_Impl");

        var batch = new BatchOperationService(fixture.Config, new RepoActionService(config: fixture.Config),
            paths: new PathPolicy(fixture.Workspace));
        batch.CleanupTrash(30);

        Assert.True(File.Exists(protectedFile));
        Assert.False(File.Exists(unrelated));
    }

    [Fact]
    public void DirectTrashCleanupRejectsMissingJournalWithInvalidPresenceMarker()
    {
        using var fixture = new Fixture();
        var journal = new OperationJournal(fixture.Config);
        Directory.CreateDirectory(journal.DirectoryPath);
        Directory.CreateDirectory(journal.FilePath + ".present");
        var backup = fixture.Trash(OldStamp(), "Demo_Impl");
        var batch = new BatchOperationService(fixture.Config, new RepoActionService(config: fixture.Config),
            paths: new PathPolicy(fixture.Workspace));

        Assert.Throws<IOException>(() => batch.CleanupTrash(30));
        Assert.True(File.Exists(backup));
    }

    [Fact]
    public async Task CorruptJournalAfterStartupFailsClosedAndReportsErrors()
    {
        using var fixture = new Fixture();
        var repo = fixture.Repository("Demo_Impl");
        using var snapshots = new SnapshotService(fixture.Config);
        using var router = new HostCommandRouter(fixture.Config, snapshots);
        await router.StartupRetention;
        var backup = fixture.Trash(OldStamp(), "Demo_Impl");
        var refs = fixture.CreateOldRefs(repo);
        var journal = new OperationJournal(fixture.Config);
        File.AppendAllText(journal.FilePath, "{broken journal\n");

        Assert.False((await Call(router, "getBackupReviews", new { })).Ok);
        Assert.False((await Call(router, "confirmBackupReview", new { id = "unknown", confirm = true })).Ok);
        Assert.False((await Call(router, "cleanupRetention", new { })).Ok);
        Assert.True(File.Exists(backup));
        Assert.All(refs, reference => Assert.True(HasRef(repo, reference), reference));
    }

    [Fact]
    public async Task DeletedJournalAfterTrackedOperationDoesNotBecomeAnEmptyHistory()
    {
        using var fixture = new Fixture();
        var journal = new OperationJournal(fixture.Config);
        var entry = journal.Begin("RECLONE", "Demo", "IMPL", null,
            Path.Combine(fixture.Workspace, "Demo_Impl"))!;
        Assert.True(journal.MarkUnknown(entry));
        using var snapshots = new SnapshotService(fixture.Config);
        using var router = new HostCommandRouter(fixture.Config, snapshots);
        await router.StartupRetention;
        var backup = fixture.Trash(OldStamp(), "Demo_Impl");
        File.Delete(journal.FilePath);

        Assert.False((await Call(router, "getBackupReviews", new { })).Ok);
        Assert.False((await Call(router, "cleanupRetention", new { })).Ok);
        Assert.True(File.Exists(backup));
    }

    [Fact]
    public async Task RecoveryFailureRejectsReviewRequestsAndSkipsCleanup()
    {
        using var fixture = new Fixture();
        var journal = new OperationJournal(fixture.Config);
        Directory.CreateDirectory(journal.DirectoryPath);
        File.WriteAllText(journal.FilePath, "{broken\n");
        var backup = fixture.Trash(OldStamp(), "Demo_Impl");
        using var snapshots = new SnapshotService(fixture.Config);
        using var router = new HostCommandRouter(fixture.Config, snapshots);
        await router.StartupRetention;

        var list = await Call(router, "getBackupReviews", new { });
        var confirm = await Call(router, "confirmBackupReview", new { id = "anything", confirm = true });
        Assert.False(list.Ok);
        Assert.False(confirm.Ok);
        Assert.Equal(BridgeErrorCodes.Internal, list.Error!.Code);
        Assert.Equal(BridgeErrorCodes.Internal, confirm.Error!.Code);
        Assert.True(File.Exists(backup));
    }

    [Fact]
    public async Task MissingJournalAssociatedJobSurfacesRecoveryFailure()
    {
        using var fixture = new Fixture();
        var journal = new OperationJournal(fixture.Config);
        var entry = journal.Begin("DELETE", "Demo", "IMPL", null,
            Path.Combine(fixture.Workspace, "Demo_Impl"), "missing-job", "missing-job:1")!;
        Assert.True(journal.MarkUnknown(entry));
        var backup = fixture.Trash(OldStamp(), "Demo_Impl");
        using var snapshots = new SnapshotService(fixture.Config);
        using var router = new HostCommandRouter(fixture.Config, snapshots);
        await router.StartupRetention;

        var list = await Call(router, "getBackupReviews", new { });
        Assert.False(list.Ok);
        Assert.Equal(BridgeErrorCodes.Internal, list.Error!.Code);
        Assert.False((await Call(router, "cleanupRetention", new { })).Ok);
        Assert.True(File.Exists(backup));
    }

    [Fact]
    public async Task ConfirmationDoesNotOverwriteLaterRecoveryAuditUpdates()
    {
        using var fixture = new Fixture();
        var journal = new OperationJournal(fixture.Config);
        var entry = journal.Begin("SYNC", "Demo", "IMPL", null,
            Path.Combine(fixture.Workspace, "Demo_Impl"))!;
        Assert.True(journal.MarkUnknown(entry));
        using var snapshots = new SnapshotService(fixture.Config);
        using var router = new HostCommandRouter(fixture.Config, snapshots);
        await router.StartupRetention;
        var stale = journal.ReadAll().Last(row => row.Id == entry.Id) with { AuditRecorded = false };
        Assert.True((await Call(router, "confirmBackupReview", new { id = entry.Id, confirm = true })).Ok);

        Assert.True(journal.MarkReconcileAuditRecorded(stale));
        Assert.True(journal.ReadAll().Last(row => row.Id == entry.Id).AuditRecorded);
        Assert.Equal(0, (await Page(router, 20, 0)).GetProperty("total").GetInt32());
    }

    [Fact]
    public async Task ConfirmationPersistsItsOperationTimeAndActor()
    {
        using var fixture = new Fixture();
        var journal = new OperationJournal(fixture.Config);
        var entry = journal.Begin("DELETE", "Demo", "IMPL", null,
            Path.Combine(fixture.Workspace, "Demo_Impl"))!;
        Assert.True(journal.MarkUnknown(entry));
        using var snapshots = new SnapshotService(fixture.Config);
        using var router = new HostCommandRouter(fixture.Config, snapshots);
        await router.StartupRetention;
        var before = DateTimeOffset.UtcNow;

        Assert.True((await Call(router, "confirmBackupReview", new { id = entry.Id, confirm = true })).Ok);

        var record = Assert.Single(Directory.GetFiles(Path.Combine(journal.DirectoryPath, "backup-reviews"), "reviewed-*.json"));
        using var document = JsonDocument.Parse(File.ReadAllText(record));
        Assert.Equal(entry.Id, document.RootElement.GetProperty("id").GetString());
        Assert.Equal(Environment.UserName, document.RootElement.GetProperty("reviewedBy").GetString());
        var reviewedAt = DateTimeOffset.Parse(document.RootElement.GetProperty("reviewedAt").GetString()!, CultureInfo.InvariantCulture);
        Assert.InRange(reviewedAt, before.AddSeconds(-1), DateTimeOffset.UtcNow.AddSeconds(1));
    }

    [Fact]
    public async Task CorruptConfirmationFailsClosed()
    {
        using var fixture = new Fixture();
        var journal = new OperationJournal(fixture.Config);
        var entry = journal.Begin("DELETE", "Demo", "IMPL", null,
            Path.Combine(fixture.Workspace, "Demo_Impl"))!;
        Assert.True(journal.MarkUnknown(entry));
        using var snapshots = new SnapshotService(fixture.Config);
        using var router = new HostCommandRouter(fixture.Config, snapshots);
        await router.StartupRetention;
        Assert.True((await Call(router, "confirmBackupReview", new { id = entry.Id, confirm = true })).Ok);
        var record = Assert.Single(Directory.GetFiles(Path.Combine(journal.DirectoryPath, "backup-reviews"), "reviewed-*.json"));
        File.WriteAllText(record, "{broken");
        var backup = fixture.Trash(OldStamp(), "Demo_Impl");

        Assert.False((await Call(router, "getBackupReviews", new { })).Ok);
        Assert.False((await Call(router, "cleanupRetention", new { })).Ok);
        Assert.True(File.Exists(backup));
    }

    [Fact]
    public async Task ReviewPagesShrinkWithoutHidingItemsWhenResponsesWouldBeTooLarge()
    {
        using var fixture = new Fixture();
        using var snapshots = new SnapshotService(fixture.Config);
        using var router = new HostCommandRouter(fixture.Config, snapshots);
        await router.StartupRetention;
        var journal = new OperationJournal(fixture.Config);
        for (var index = 0; index < 3; index++)
            AppendLegacyReview(journal, "large-" + index, new string('x', 600_000));

        var first = await Page(router, 3, 0);
        var items = first.GetProperty("items").GetArrayLength();
        Assert.InRange(items, 1, 2);
        Assert.Equal(3, first.GetProperty("total").GetInt32());
        Assert.Equal(items, first.GetProperty("nextOffset").GetInt32());
        Assert.True(JsonSerializer.Serialize(first, WebJson).Length < HostCommandRouter.MaxResponseBytes);
        var second = await Page(router, 3, items);
        Assert.Equal(3, second.GetProperty("total").GetInt32());
        Assert.True(second.GetProperty("items").GetArrayLength() > 0);
        var end = items + second.GetProperty("items").GetArrayLength();
        if (end < 3) Assert.Equal(end, second.GetProperty("nextOffset").GetInt32());
        else Assert.Equal(JsonValueKind.Null, second.GetProperty("nextOffset").ValueKind);
    }

    [Fact]
    public async Task OversizedSingleReviewReturnsAnExplicitError()
    {
        using var fixture = new Fixture();
        using var snapshots = new SnapshotService(fixture.Config);
        using var router = new HostCommandRouter(fixture.Config, snapshots);
        await router.StartupRetention;
        var journal = new OperationJournal(fixture.Config);
        AppendLegacyReview(journal, "oversized", new string('x', HostCommandRouter.MaxResponseBytes + 1));

        var result = await Call(router, "getBackupReviews", new { limit = 1, offset = 0 });
        Assert.False(result.Ok);
        Assert.Equal(BridgeErrorCodes.ResponseTooLarge, result.Error!.Code);
    }

    [Fact]
    public async Task CleanupSerializesWithNewOperationsAndReviewConfirmation()
    {
        using var fixture = new Fixture();
        var repo = fixture.Repository("Demo_Impl");
        var journal = new OperationJournal(fixture.Config);
        using var snapshots = new SnapshotService(fixture.Config);
        using var router = new HostCommandRouter(fixture.Config, snapshots);
        await router.StartupRetention;

        var refs = fixture.CreateOldRefs(repo);
        var unknown = journal.Begin("SYNC", "Demo", "IMPL", null, repo)!;
        Assert.True(journal.MarkUnknown(unknown));
        var gate = new PausingGit();
        var retention = new RetentionService(fixture.Config, new OperationAuditService(fixture.Config),
            new BackupRefService(fixture.Config, gate), journal);
        var cleanup = retention.RunAsync(writeAudit: false);
        await gate.Entered.Task.WaitAsync(TimeSpan.FromSeconds(10));

        var enteredBegin = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var begin = Task.Run(() =>
        {
            enteredBegin.SetResult();
            return journal.Begin("SYNC", "Demo", "IMPL", null, repo);
        });
        await enteredBegin.Task;
        var confirm = Call(router, "confirmBackupReview", new { id = unknown.Id, confirm = true });
        try
        {
            Assert.NotSame(begin, await Task.WhenAny(begin, Task.Delay(250)));
            Assert.NotSame(confirm, await Task.WhenAny(confirm, Task.Delay(250)));
        }
        finally
        {
            gate.Release.TrySetResult();
        }

        await cleanup.WaitAsync(TimeSpan.FromSeconds(10));
        var active = await begin.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.NotNull(active);
        Assert.True((await confirm.WaitAsync(TimeSpan.FromSeconds(10))).Ok);
        Assert.All(refs, reference => Assert.True(HasRef(repo, reference), reference));
        Assert.False((await Call(router, "confirmBackupReview", new { id = active.Id, confirm = true })).Ok);
        await fixture.Retention(journal).RunAsync(writeAudit: false);
        Assert.All(refs, reference => Assert.True(HasRef(repo, reference), reference));
        Assert.True(journal.MarkUnknown(active));
        Assert.True((await Call(router, "confirmBackupReview", new { id = active.Id, confirm = true })).Ok);
        await fixture.Retention(journal).RunAsync(writeAudit: false);
        Assert.All(refs, reference => Assert.False(HasRef(repo, reference), reference));
    }

    private static async Task<JsonElement> Page(HostCommandRouter router, int limit, int offset)
    {
        var result = await Call(router, "getBackupReviews", new { limit, offset });
        Assert.True(result.Ok, result.Error?.Message);
        return Data(result);
    }

    private static async Task CreateJunction(string link, string target)
    {
        var info = new ProcessStartInfo("cmd.exe")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        foreach (var argument in new[] { "/c", "mklink", "/J", link, target })
            info.ArgumentList.Add(argument);
        using var process = Process.Start(info)!;
        var output = await process.StandardOutput.ReadToEndAsync();
        var error = await process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();
        Assert.True(process.ExitCode == 0, output + error);
    }

    private static Task<CommandResult> Call(HostCommandRouter router, string method, object parameters) =>
        router.DispatchAsync(method, JsonSerializer.SerializeToElement(parameters), CancellationToken.None);

    private static JsonElement Data(CommandResult result) => JsonSerializer.SerializeToElement(result.Data, WebJson);

    private static bool HasRef(string repo, string reference) =>
        TestGit.Capture(repo, "for-each-ref", "--format=%(refname)", reference) == reference;

    private static string OldStamp() =>
        DateTime.UtcNow.AddDays(-40).ToString("yyyyMMddHHmmss", CultureInfo.InvariantCulture);

    [DllImport("kernel32.dll", EntryPoint = "CreateFileW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle OpenDirectoryForDelete(string path, uint access, uint share,
        IntPtr security, uint disposition, uint flags, IntPtr template);

    private static void AppendLegacyReview(OperationJournal journal, string id, string localPath)
    {
        var entry = new JournalEntry(id, "2026-01-01T00:00:00Z", "SYNC", "Demo", "IMPL", null,
            OperationJournal.StatusStarted, localPath);
        Assert.True(journal.Reconcile(entry, JournalReconciler.UnknownApplied, null));
    }

    private sealed class PausingGit : GitCli
    {
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override async Task<GitResult> RunAsync(string workingDirectory, IReadOnlyList<string> arguments,
            CancellationToken cancellationToken = default, TimeSpan? timeout = null,
            IReadOnlyDictionary<string, string>? extraEnvironment = null)
        {
            if (arguments.Count > 0 && arguments[0] == "for-each-ref"
                && arguments.Contains(BackupRefService.SyncRefPrefix))
            {
                Entered.TrySetResult();
                await Release.Task.WaitAsync(cancellationToken);
            }
            return await base.RunAsync(workingDirectory, arguments, cancellationToken, timeout, extraEnvironment);
        }
    }

    private sealed class PausingRestoreVerificationGit(string reference) : GitCli
    {
        public TaskCompletionSource Verified { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override async Task<GitResult> RunAsync(string workingDirectory, IReadOnlyList<string> arguments,
            CancellationToken cancellationToken = default, TimeSpan? timeout = null,
            IReadOnlyDictionary<string, string>? extraEnvironment = null)
        {
            var result = await base.RunAsync(workingDirectory, arguments, cancellationToken, timeout, extraEnvironment);
            if (arguments.Count > 0 && arguments[0] == "rev-parse"
                && arguments.Contains(reference + "^{commit}"))
            {
                Assert.True(result.Success);
                Verified.TrySetResult();
                await Release.Task.WaitAsync(cancellationToken);
            }
            return result;
        }
    }

    private sealed class Fixture : IDisposable
    {
        private readonly string _root = Path.GetFullPath(Path.Combine(
            "artifacts", "backup-review-fixtures", Guid.NewGuid().ToString("N")));

        public Fixture()
        {
            Workspace = Path.Combine(_root, "workspace");
            Directory.CreateDirectory(Workspace);
            Config = new AppConfig
            {
                WorkspaceRoot = Workspace,
                AuditRoot = Path.Combine(_root, "audit"),
                JobsRoot = Path.Combine(_root, "jobs"),
                JournalRoot = Path.Combine(_root, "journal"),
                DatabasePath = Path.Combine(_root, "db", "test.db"),
                ExportsRoot = Path.Combine(_root, "exports")
            };
        }

        public string Workspace { get; }
        public AppConfig Config { get; }

        public string Repository(string name)
        {
            var path = Path.Combine(Workspace, name);
            TestGit.InitRepo(path);
            File.WriteAllText(Path.Combine(path, "fixture.txt"), "fixture");
            TestGit.CommitAll(path, "fixture");
            return path;
        }

        public string[] CreateOldRefs(string repo)
        {
            var stamp = OldStamp();
            var head = TestGit.Capture(repo, "rev-parse", "HEAD");
            var refs = new[]
            {
                $"refs/backup/sync/{stamp}/IMPL",
                $"refs/backup/restore/{stamp}/IMPL",
                $"refs/baseline/create/{stamp}/main/IMPL"
            };
            foreach (var reference in refs) TestGit.Run(repo, "update-ref", reference, head);
            return refs;
        }

        public string Trash(string stamp, string name)
        {
            var directory = Path.Combine(Workspace, ".trash", stamp, name);
            Directory.CreateDirectory(directory);
            var file = Path.Combine(directory, "important.txt");
            File.WriteAllText(file, "important");
            return file;
        }

        public RetentionService Retention(OperationJournal journal) =>
            new(Config, new OperationAuditService(Config), journal: journal);

        public void Dispose()
        {
            using var connection = new SqliteConnection(new SqliteConnectionStringBuilder
            {
                DataSource = Config.DatabasePath,
                Mode = SqliteOpenMode.ReadWriteCreate,
                Pooling = true
            }.ToString());
            SqliteConnection.ClearPool(connection);
            try
            {
                if (Directory.Exists(_root))
                {
                    foreach (var file in Directory.EnumerateFiles(_root, "*", SearchOption.AllDirectories))
                        File.SetAttributes(file, File.GetAttributes(file) & ~FileAttributes.ReadOnly);
                    Directory.Delete(_root, recursive: true);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // A background startup task may still be closing its SQLite connection.
            }
        }
    }
}
