using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using MbdGitTool.Core.Contracts;
using MbdGitTool.Core.Domain;
using MbdGitTool.Core.Security;
using MbdGitTool.Host.Services;

namespace MbdGitTool.Host.Tests;

public sealed class BatchSyncSafetyTests
{
    private const string ComponentId = "CF100A_Demo";
    private const string RepoType = "IMPL";

    [Fact]
    public async Task FetchFailure_DoesNotResetToCachedOriginOrStashChanges()
    {
        using var fixture = GitRemoteFixture.Create();
        fixture.CommitAndPushFromA("cached remote advance");
        TestGit.Run(fixture.CloneB, "fetch", "-q", "origin");
        var cachedRemote = TestGit.Capture(fixture.CloneB, "rev-parse", "origin/main");
        var snapshot = Snapshot(fixture, "BEHIND");
        var head = GitRemoteFixture.Head(fixture.CloneB);
        File.WriteAllText(Path.Combine(fixture.CloneB, "README.md"), "local change");
        File.WriteAllText(Path.Combine(fixture.CloneB, "untracked.txt"), "untracked");
        TestGit.Run(fixture.CloneB, "remote", "set-url", "origin", Path.Combine(fixture.Root, "unreachable.git"));

        var result = await Service(fixture).SyncAsync(snapshot, ComponentId, RepoType, Arguments(), CancellationToken.None);

        Assert.Equal(JobItemStates.Failed, result.State);
        Assert.Equal(BridgeErrorCodes.GitFailed, result.ErrorCode);
        Assert.Equal(cachedRemote, TestGit.Capture(fixture.CloneB, "rev-parse", "origin/main"));
        AssertUnchanged(fixture, head);
        Assert.Equal("local change", File.ReadAllText(Path.Combine(fixture.CloneB, "README.md")));
        Assert.Equal("untracked", File.ReadAllText(Path.Combine(fixture.CloneB, "untracked.txt")));
        Assert.Contains("fetch", result.Message!, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Sync_DoesNotOverwriteIgnoredFileInTargetTree()
    {
        using var fixture = GitRemoteFixture.Create();
        File.AppendAllText(Path.Combine(fixture.CloneB, ".git", "info", "exclude"), "\nprotected.bin\n");
        var protectedPath = Path.Combine(fixture.CloneB, "protected.bin");
        File.WriteAllText(protectedPath, "local ignored content");
        var snapshot = Snapshot(fixture);
        var head = GitRemoteFixture.Head(fixture.CloneB);
        File.WriteAllText(Path.Combine(fixture.CloneA, "protected.bin"), "remote tracked content");
        TestGit.CommitAll(fixture.CloneA, "remote file");
        TestGit.Run(fixture.CloneA, "push", "-q", "origin", "main");

        var result = await Service(fixture).SyncAsync(snapshot, ComponentId, RepoType, Arguments(), CancellationToken.None);

        Assert.Equal(BridgeErrorCodes.WorktreeOverwrite, result.ErrorCode);
        Assert.Equal(head, GitRemoteFixture.Head(fixture.CloneB));
        Assert.Equal("local ignored content", File.ReadAllText(protectedPath));
    }

    [Fact]
    public async Task Sync_RechecksIgnoredFilesAfterBackupBeforeReset()
    {
        using var fixture = GitRemoteFixture.Create();
        File.AppendAllText(Path.Combine(fixture.CloneB, ".git", "info", "exclude"), "\nprotected.bin\n");
        var protectedPath = Path.Combine(fixture.CloneB, "protected.bin");
        var snapshot = Snapshot(fixture);
        var head = GitRemoteFixture.Head(fixture.CloneB);
        File.WriteAllText(Path.Combine(fixture.CloneA, "protected.bin"), "remote tracked content");
        TestGit.CommitAll(fixture.CloneA, "remote file");
        TestGit.Run(fixture.CloneA, "push", "-q", "origin", "main");

        var result = await Service(fixture, new CreateIgnoredAfterBackup(protectedPath)).SyncAsync(
            snapshot, ComponentId, RepoType, Arguments(), CancellationToken.None);

        Assert.Equal(BridgeErrorCodes.WorktreeOverwrite, result.ErrorCode);
        Assert.Equal(head, GitRemoteFixture.Head(fixture.CloneB));
        Assert.Equal("new ignored content", File.ReadAllText(protectedPath));
        Assert.NotNull(result.BackupRef);
    }

    [Fact]
    public async Task SuccessfulFetch_UpdatesTargetBranchEvenWhenConfiguredRefspecExcludesIt()
    {
        using var fixture = GitRemoteFixture.Create();
        TestGit.Run(fixture.CloneA, "push", "-q", "origin", "main:other");
        TestGit.Run(fixture.CloneB, "config", "--replace-all", "remote.origin.fetch",
            "+refs/heads/other:refs/remotes/origin/other");
        var snapshot = Snapshot(fixture);
        var head = GitRemoteFixture.Head(fixture.CloneB);
        fixture.CommitAndPushFromA("new remote main");
        var remoteHead = GitRemoteFixture.BareHead(fixture.BarePath);

        var result = await Service(fixture).SyncAsync(snapshot, ComponentId, RepoType, Arguments(), CancellationToken.None);

        Assert.Equal(JobItemStates.Ok, result.State);
        Assert.Equal(remoteHead, GitRemoteFixture.Head(fixture.CloneB));
        Assert.Equal(remoteHead, TestGit.Capture(fixture.CloneB, "rev-parse", "refs/remotes/origin/main"));
        Assert.NotNull(result.BackupRef);
        Assert.Equal(head, TestGit.Capture(fixture.CloneB, "rev-parse", result.BackupRef!));
        Assert.NotEmpty(TestGit.Capture(fixture.CloneB, "rev-parse", "refs/remotes/origin/other"));
    }

    [Fact]
    public async Task ConcurrentFetchHeadAndTrackingRefReplacement_DoesNotResetToStaleCommit()
    {
        using var fixture = GitRemoteFixture.Create();
        var snapshot = Snapshot(fixture);
        var head = GitRemoteFixture.Head(fixture.CloneB);
        fixture.CommitAndPushFromA("remote advance");

        var result = await Service(fixture, new ReplaceFetchResult(head)).SyncAsync(
            snapshot, ComponentId, RepoType, Arguments(), CancellationToken.None);

        Assert.Equal(JobItemStates.Failed, result.State);
        Assert.Equal(BridgeErrorCodes.ConcurrentChange, result.ErrorCode);
        AssertUnchanged(fixture, head);
    }

    [Fact]
    public async Task MissingCachedTarget_FetchesExistingRemoteBranchBeforeReset()
    {
        using var fixture = GitRemoteFixture.Create();
        TestGit.Run(fixture.CloneA, "push", "-q", "origin", "main:other");
        TestGit.Run(fixture.CloneB, "config", "--replace-all", "remote.origin.fetch",
            "+refs/heads/other:refs/remotes/origin/other");
        var snapshot = Snapshot(fixture);
        var head = GitRemoteFixture.Head(fixture.CloneB);
        TestGit.Run(fixture.CloneB, "update-ref", "-d", "refs/remotes/origin/main");
        fixture.CommitAndPushFromA("new remote main");
        var remoteHead = GitRemoteFixture.BareHead(fixture.BarePath);

        var result = await Service(fixture).SyncAsync(snapshot, ComponentId, RepoType, Arguments(), CancellationToken.None);

        Assert.Equal(JobItemStates.Ok, result.State);
        Assert.Equal(remoteHead, GitRemoteFixture.Head(fixture.CloneB));
        Assert.Equal(remoteHead, TestGit.Capture(fixture.CloneB, "rev-parse", "refs/remotes/origin/main"));
        Assert.NotNull(result.BackupRef);
        Assert.Equal(head, TestGit.Capture(fixture.CloneB, "rev-parse", result.BackupRef!));
    }

    [Fact]
    public async Task SuccessfulGeneralFetch_WhenTargetBranchWasDeleted_DoesNotUseCachedTarget()
    {
        using var fixture = GitRemoteFixture.Create();
        fixture.CommitAndPushFromA("cached target");
        TestGit.Run(fixture.CloneB, "fetch", "-q", "origin");
        TestGit.Run(fixture.CloneA, "push", "-q", "origin", "main:other");
        TestGit.Run(fixture.CloneB, "config", "--replace-all", "remote.origin.fetch",
            "+refs/heads/other:refs/remotes/origin/other");
        var snapshot = Snapshot(fixture, "BEHIND");
        var head = GitRemoteFixture.Head(fixture.CloneB);
        var cachedRemote = TestGit.Capture(fixture.CloneB, "rev-parse", "origin/main");
        File.WriteAllText(Path.Combine(fixture.CloneB, "README.md"), "local change");
        TestGit.RunBare(fixture.BarePath, "update-ref", "-d", "refs/heads/main");

        var result = await Service(fixture).SyncAsync(snapshot, ComponentId, RepoType, Arguments(), CancellationToken.None);

        Assert.Equal(JobItemStates.Failed, result.State);
        Assert.Equal(cachedRemote, TestGit.Capture(fixture.CloneB, "rev-parse", "origin/main"));
        AssertUnchanged(fixture, head);
        Assert.Equal("local change", File.ReadAllText(Path.Combine(fixture.CloneB, "README.md")));
    }

    [Fact]
    public async Task FetchMakesPreviouslySyncedBranchDiverged_RequiresTypedConfirmation()
    {
        using var fixture = GitRemoteFixture.Create();
        fixture.CommitAndPushFromA("original remote tip");
        TestGit.Run(fixture.CloneB, "fetch", "-q", "origin");
        TestGit.Run(fixture.CloneB, "reset", "--hard", "origin/main");
        var snapshot = Snapshot(fixture);
        var head = GitRemoteFixture.Head(fixture.CloneB);
        TestGit.Run(fixture.CloneA, "reset", "--hard", "HEAD~1");
        File.WriteAllText(Path.Combine(fixture.CloneA, "rewritten.txt"), "rewritten remote tip");
        TestGit.CommitAll(fixture.CloneA, "rewritten remote tip");
        TestGit.Run(fixture.CloneA, "push", "-q", "--force", "origin", "main");
        var remoteHead = GitRemoteFixture.BareHead(fixture.BarePath);
        var service = Service(fixture);

        var blocked = await service.SyncAsync(snapshot, ComponentId, RepoType, Arguments(), CancellationToken.None);

        Assert.Equal(JobItemStates.Skipped, blocked.State);
        Assert.Equal(BridgeErrorCodes.ConfirmRequired, blocked.ErrorCode);
        Assert.Equal(remoteHead, TestGit.Capture(fixture.CloneB, "rev-parse", "origin/main"));
        AssertUnchanged(fixture, head);

        var confirmed = await service.SyncAsync(
            snapshot, ComponentId, RepoType, Arguments(confirmText: ComponentId), CancellationToken.None);

        Assert.Equal(JobItemStates.Ok, confirmed.State);
        Assert.Equal(remoteHead, GitRemoteFixture.Head(fixture.CloneB));
        Assert.NotNull(confirmed.BackupRef);
        Assert.Equal(head, TestGit.Capture(fixture.CloneB, "rev-parse", confirmed.BackupRef!));
    }

    [Fact]
    public async Task FetchMakesPreviouslySyncedBranchAhead_BlocksEvenWithTypedConfirmation()
    {
        using var fixture = GitRemoteFixture.Create();
        fixture.CommitAndPushFromA("original remote tip");
        TestGit.Run(fixture.CloneB, "fetch", "-q", "origin");
        TestGit.Run(fixture.CloneB, "reset", "--hard", "origin/main");
        var snapshot = Snapshot(fixture);
        var head = GitRemoteFixture.Head(fixture.CloneB);
        TestGit.Run(fixture.CloneA, "reset", "--hard", "HEAD~1");
        TestGit.Run(fixture.CloneA, "push", "-q", "--force", "origin", "main");

        var result = await Service(fixture).SyncAsync(
            snapshot, ComponentId, RepoType, Arguments(confirmText: ComponentId), CancellationToken.None);

        Assert.Equal(JobItemStates.Skipped, result.State);
        Assert.Equal(BridgeErrorCodes.ActionNotAllowed, result.ErrorCode);
        AssertUnchanged(fixture, head);
    }

    [Fact]
    public async Task DirectDryRun_DoesNotFetchResetBackupOrStash()
    {
        using var fixture = GitRemoteFixture.Create();
        var snapshot = Snapshot(fixture);
        var head = GitRemoteFixture.Head(fixture.CloneB);
        var remoteBefore = TestGit.Capture(fixture.CloneB, "rev-parse", "origin/main");
        File.WriteAllText(Path.Combine(fixture.CloneB, "README.md"), "preview change");
        File.WriteAllText(Path.Combine(fixture.CloneB, "untracked.txt"), "preview untracked");
        fixture.CommitAndPushFromA("remote after preview snapshot");

        var result = await Service(fixture).SyncAsync(
            snapshot, ComponentId, RepoType, Arguments(dryRun: true), CancellationToken.None);

        Assert.Equal(JobItemStates.Preview, result.State);
        Assert.Equal(remoteBefore, TestGit.Capture(fixture.CloneB, "rev-parse", "origin/main"));
        AssertUnchanged(fixture, head);
        Assert.Equal("preview change", File.ReadAllText(Path.Combine(fixture.CloneB, "README.md")));
        Assert.Equal("preview untracked", File.ReadAllText(Path.Combine(fixture.CloneB, "untracked.txt")));
    }

    [Fact]
    public async Task BranchChangedAtSameHeadBeforeFetch_DoesNotResetAnotherBranch()
    {
        using var fixture = GitRemoteFixture.Create();
        var snapshot = Snapshot(fixture);
        var head = GitRemoteFixture.Head(fixture.CloneB);
        TestGit.Run(fixture.CloneB, "switch", "-q", "-c", "other");
        fixture.CommitAndPushFromA("remote advance");

        var result = await Service(fixture).SyncAsync(snapshot, ComponentId, RepoType, Arguments(), CancellationToken.None);

        Assert.Equal(JobItemStates.Failed, result.State);
        Assert.Equal(BridgeErrorCodes.ConcurrentChange, result.ErrorCode);
        Assert.Equal("other", GitRemoteFixture.Branch(fixture.CloneB));
        AssertUnchanged(fixture, head);
    }

    [Fact]
    public async Task BranchChangedAtSameHeadDuringFetch_DoesNotResetAnotherBranch()
    {
        using var fixture = GitRemoteFixture.Create();
        var snapshot = Snapshot(fixture);
        var head = GitRemoteFixture.Head(fixture.CloneB);
        TestGit.Run(fixture.CloneB, "branch", "other");
        fixture.CommitAndPushFromA("remote advance");

        var result = await Service(fixture, new SwitchBranchAfterFetch()).SyncAsync(
            snapshot, ComponentId, RepoType, Arguments(), CancellationToken.None);

        Assert.Equal(JobItemStates.Failed, result.State);
        Assert.Equal(BridgeErrorCodes.ConcurrentChange, result.ErrorCode);
        Assert.Equal("other", GitRemoteFixture.Branch(fixture.CloneB));
        AssertUnchanged(fixture, head);
    }

    [Fact]
    public async Task MergeBeginsDuringFetch_DoesNotOverwriteInProgressOperation()
    {
        using var fixture = GitRemoteFixture.Create();
        TestGit.Run(fixture.CloneB, "switch", "-q", "-c", "feature");
        File.WriteAllText(Path.Combine(fixture.CloneB, "feature.txt"), "feature");
        TestGit.CommitAll(fixture.CloneB, "feature");
        TestGit.Run(fixture.CloneB, "switch", "-q", "main");
        var snapshot = Snapshot(fixture);
        var head = GitRemoteFixture.Head(fixture.CloneB);
        fixture.CommitAndPushFromA("remote advance");

        var result = await Service(fixture, new BeginMergeAfterFetch(removeMergeMarker: false)).SyncAsync(
            snapshot, ComponentId, RepoType, Arguments(), CancellationToken.None);

        Assert.Equal(JobItemStates.Skipped, result.State);
        Assert.Equal(BridgeErrorCodes.RepoBusy, result.ErrorCode);
        Assert.Equal(head, GitRemoteFixture.Head(fixture.CloneB));
        Assert.True(File.Exists(Path.Combine(fixture.CloneB, ".git", "MERGE_HEAD")));
        Assert.Equal("feature", File.ReadAllText(Path.Combine(fixture.CloneB, "feature.txt")));
        Assert.Empty(TestGit.Capture(fixture.CloneB, "for-each-ref", "--format=%(refname)", "refs/backup/sync"));
        Assert.Empty(TestGit.Capture(fixture.CloneB, "stash", "list"));
    }

    [Fact]
    public async Task UnmergedIndexAppearsDuringFetch_DoesNotCleanUntrackedOrReset()
    {
        using var fixture = GitRemoteFixture.Create();
        TestGit.Run(fixture.CloneB, "switch", "-q", "-c", "feature");
        File.WriteAllText(Path.Combine(fixture.CloneB, "README.md"), "feature");
        TestGit.CommitAll(fixture.CloneB, "feature");
        TestGit.Run(fixture.CloneB, "switch", "-q", "main");
        File.WriteAllText(Path.Combine(fixture.CloneA, "README.md"), "remote main");
        TestGit.CommitAll(fixture.CloneA, "remote main");
        TestGit.Run(fixture.CloneA, "push", "-q", "origin", "main");
        TestGit.Run(fixture.CloneB, "fetch", "-q", "origin");
        TestGit.Run(fixture.CloneB, "reset", "--hard", "origin/main");
        var snapshot = Snapshot(fixture);
        var head = GitRemoteFixture.Head(fixture.CloneB);
        var untracked = Path.Combine(fixture.CloneB, "untracked.txt");
        File.WriteAllText(untracked, "keep");
        fixture.CommitAndPushFromA("remote advance");

        var result = await Service(fixture, new BeginMergeAfterFetch(removeMergeMarker: true)).SyncAsync(
            snapshot, ComponentId, RepoType,
            Arguments(confirmText: ComponentId) with { CleanUntracked = true }, CancellationToken.None);

        Assert.Equal(JobItemStates.Skipped, result.State);
        Assert.Equal(BridgeErrorCodes.ActionNotAllowed, result.ErrorCode);
        Assert.Equal(head, GitRemoteFixture.Head(fixture.CloneB));
        Assert.Equal("keep", File.ReadAllText(untracked));
        Assert.NotEmpty(TestGit.Capture(fixture.CloneB, "ls-files", "--unmerged"));
        Assert.Empty(TestGit.Capture(fixture.CloneB, "for-each-ref", "--format=%(refname)", "refs/backup/sync"));
    }

    [Fact]
    public async Task BranchChangedDuringStash_DoesNotResetAnotherBranch()
    {
        using var fixture = GitRemoteFixture.Create();
        var snapshot = Snapshot(fixture);
        var head = GitRemoteFixture.Head(fixture.CloneB);
        TestGit.Run(fixture.CloneB, "branch", "other");
        File.WriteAllText(Path.Combine(fixture.CloneB, "README.md"), "local change");
        fixture.CommitAndPushFromA("remote advance");

        var result = await Service(fixture, new SwitchBranchDuringStash()).SyncAsync(
            snapshot, ComponentId, RepoType, Arguments(), CancellationToken.None);

        Assert.Equal(JobItemStates.Failed, result.State);
        Assert.Equal(BridgeErrorCodes.ConcurrentChange, result.ErrorCode);
        Assert.Equal("other", GitRemoteFixture.Branch(fixture.CloneB));
        Assert.Equal(head, GitRemoteFixture.Head(fixture.CloneB));
        Assert.NotNull(result.BackupRef);
        Assert.Equal(head, TestGit.Capture(fixture.CloneB, "rev-parse", result.BackupRef!));
        Assert.Contains(BatchOperationService.AutoStashMessage, TestGit.Capture(fixture.CloneB, "stash", "list"));
    }

    [Fact]
    public async Task WorkingTreeChangesAfterStash_DoesNotDiscardNewChanges()
    {
        using var fixture = GitRemoteFixture.Create();
        var snapshot = Snapshot(fixture);
        var head = GitRemoteFixture.Head(fixture.CloneB);
        File.WriteAllText(Path.Combine(fixture.CloneB, "README.md"), "original local change");
        fixture.CommitAndPushFromA("remote advance");

        var result = await Service(fixture, new ChangeWorkingTreeAfterStash()).SyncAsync(
            snapshot, ComponentId, RepoType, Arguments(), CancellationToken.None);

        Assert.Equal(JobItemStates.Failed, result.State);
        Assert.Equal(BridgeErrorCodes.ConcurrentChange, result.ErrorCode);
        Assert.Equal(head, GitRemoteFixture.Head(fixture.CloneB));
        Assert.Equal("new concurrent change", File.ReadAllText(Path.Combine(fixture.CloneB, "README.md")));
        Assert.NotNull(result.BackupRef);
        Assert.Equal(head, TestGit.Capture(fixture.CloneB, "rev-parse", result.BackupRef!));
        Assert.Contains(BatchOperationService.AutoStashMessage, TestGit.Capture(fixture.CloneB, "stash", "list"));
    }

    [Fact]
    public async Task TrackingRefChangesAfterRevalidation_DoesNotResetToUnfetchedCommit()
    {
        using var fixture = GitRemoteFixture.Create();
        var snapshot = Snapshot(fixture);
        var head = GitRemoteFixture.Head(fixture.CloneB);
        fixture.CommitAndPushFromA("fetched target");
        var fetchedHead = GitRemoteFixture.BareHead(fixture.BarePath);
        File.WriteAllText(Path.Combine(fixture.CloneB, "README.md"), "local change");

        var result = await Service(fixture, new RetargetDuringStash(head)).SyncAsync(
            snapshot, ComponentId, RepoType, Arguments(), CancellationToken.None);

        Assert.True(
            result.State == JobItemStates.Ok && GitRemoteFixture.Head(fixture.CloneB) == fetchedHead
            || result.State != JobItemStates.Ok && GitRemoteFixture.Head(fixture.CloneB) == head);
        Assert.NotNull(result.BackupRef);
        Assert.Equal(head, TestGit.Capture(fixture.CloneB, "rev-parse", result.BackupRef!));
    }

    [Theory]
    [InlineData(false, BridgeErrorCodes.GitFailed)]
    [InlineData(true, BridgeErrorCodes.Timeout)]
    public async Task FailedRelationRevalidation_DoesNotReset(bool timeout, string errorCode)
    {
        using var fixture = GitRemoteFixture.Create();
        var snapshot = Snapshot(fixture);
        var head = GitRemoteFixture.Head(fixture.CloneB);
        fixture.CommitAndPushFromA("remote advance");

        var result = await Service(fixture, new FailRelationProbe(timeout)).SyncAsync(
            snapshot, ComponentId, RepoType, Arguments(), CancellationToken.None);

        Assert.Equal(JobItemStates.Failed, result.State);
        Assert.Equal(errorCode, result.ErrorCode);
        AssertUnchanged(fixture, head);
    }

    private static BatchOperationService Service(GitRemoteFixture fixture, GitCli? git = null)
    {
        var config = TestAudit.NewConfig(fixture.Root);
        return new BatchOperationService(config, new RepoActionService(config: config), git, new PathPolicy(fixture.Root));
    }

    private static RepoRef Snapshot(GitRemoteFixture fixture, string state = "SYNCED")
    {
        var component = TestData.Snapshot(fixture.Root, new ComponentSpec(ComponentId, new[]
        {
            new RepoSpec(RepoType, fixture.CloneB, State: state, HeadSha: GitRemoteFixture.Head(fixture.CloneB))
        })).Components[0];
        return new RepoRef(ComponentId, component, component.Repos[0]);
    }

    private static StoredJobArguments Arguments(bool dryRun = false, string? confirmText = null) =>
        new(null, null, null, true, dryRun, false, false, false, false, null, confirmText);

    private sealed class CreateIgnoredAfterBackup(string path) : GitCli
    {
        public override async Task<GitResult> RunAsync(string workingDirectory, IReadOnlyList<string> arguments,
            CancellationToken cancellationToken = default, TimeSpan? timeout = null,
            IReadOnlyDictionary<string, string>? extraEnvironment = null)
        {
            var result = await base.RunAsync(workingDirectory, arguments, cancellationToken, timeout, extraEnvironment);
            if (result.Success && arguments.Count > 1 && arguments[0] == "update-ref"
                && arguments[1].StartsWith("refs/backup/sync/", StringComparison.Ordinal))
                File.WriteAllText(path, "new ignored content");
            return result;
        }
    }

    private static void AssertUnchanged(GitRemoteFixture fixture, string head)
    {
        Assert.Equal(head, GitRemoteFixture.Head(fixture.CloneB));
        Assert.Empty(TestGit.Capture(fixture.CloneB, "for-each-ref", "--format=%(refname)", "refs/backup/sync"));
        Assert.Empty(TestGit.Capture(fixture.CloneB, "stash", "list"));
    }

    private sealed class SwitchBranchAfterFetch : GitCli
    {
        private bool _switched;

        public override async Task<GitResult> RunAsync(
            string workingDirectory,
            IReadOnlyList<string> arguments,
            CancellationToken cancellationToken = default,
            TimeSpan? timeout = null,
            IReadOnlyDictionary<string, string>? extraEnvironment = null)
        {
            var result = await base.RunAsync(workingDirectory, arguments, cancellationToken, timeout, extraEnvironment);
            if (!_switched && arguments.Count > 0 && arguments[0] == "fetch" && result.Success)
            {
                _switched = true;
                TestGit.Run(workingDirectory, "switch", "-q", "other");
            }

            return result;
        }
    }

    private sealed class ReplaceFetchResult(string staleHead) : GitCli
    {
        private int _fetchCount;

        public override async Task<GitResult> RunAsync(string workingDirectory, IReadOnlyList<string> arguments,
            CancellationToken cancellationToken = default, TimeSpan? timeout = null,
            IReadOnlyDictionary<string, string>? extraEnvironment = null)
        {
            var result = await base.RunAsync(workingDirectory, arguments, cancellationToken, timeout, extraEnvironment);
            if (arguments.Count > 0 && arguments[0] == "fetch" && result.Success && ++_fetchCount == 2)
            {
                TestGit.Run(workingDirectory, "update-ref", "refs/remotes/origin/main", staleHead);
                File.WriteAllText(Path.Combine(workingDirectory, ".git", "FETCH_HEAD"),
                    staleHead + "\t\tbranch 'main' of origin\n");
            }
            return result;
        }
    }

    private sealed class BeginMergeAfterFetch(bool removeMergeMarker) : GitCli
    {
        private bool _started;

        public override async Task<GitResult> RunAsync(
            string workingDirectory,
            IReadOnlyList<string> arguments,
            CancellationToken cancellationToken = default,
            TimeSpan? timeout = null,
            IReadOnlyDictionary<string, string>? extraEnvironment = null)
        {
            var result = await base.RunAsync(workingDirectory, arguments, cancellationToken, timeout, extraEnvironment);
            if (!_started && arguments.Count > 0 && arguments[0] == "fetch" && result.Success)
            {
                _started = true;
                try
                {
                    TestGit.Run(workingDirectory, "merge", "--no-ff", "--no-commit", "feature");
                }
                catch (InvalidOperationException) when (removeMergeMarker)
                {
                    Assert.NotEmpty(TestGit.Capture(workingDirectory, "ls-files", "--unmerged"));
                }

                if (removeMergeMarker)
                {
                    File.Delete(Path.Combine(workingDirectory, ".git", "MERGE_HEAD"));
                }
            }

            return result;
        }
    }

    private sealed class RetargetDuringStash(string oldHead) : GitCli
    {
        public override async Task<GitResult> RunAsync(
            string workingDirectory,
            IReadOnlyList<string> arguments,
            CancellationToken cancellationToken = default,
            TimeSpan? timeout = null,
            IReadOnlyDictionary<string, string>? extraEnvironment = null)
        {
            if (arguments.Count > 1 && arguments[0] == "stash" && arguments[1] == "push")
            {
                TestGit.Run(workingDirectory, "update-ref", "refs/remotes/origin/main", oldHead);
            }

            return await base.RunAsync(workingDirectory, arguments, cancellationToken, timeout, extraEnvironment);
        }
    }

    private sealed class SwitchBranchDuringStash : GitCli
    {
        public override async Task<GitResult> RunAsync(
            string workingDirectory,
            IReadOnlyList<string> arguments,
            CancellationToken cancellationToken = default,
            TimeSpan? timeout = null,
            IReadOnlyDictionary<string, string>? extraEnvironment = null)
        {
            var result = await base.RunAsync(workingDirectory, arguments, cancellationToken, timeout, extraEnvironment);
            if (arguments.Count > 1 && arguments[0] == "stash" && arguments[1] == "push" && result.Success)
            {
                TestGit.Run(workingDirectory, "switch", "-q", "other");
            }

            return result;
        }
    }

    private sealed class ChangeWorkingTreeAfterStash : GitCli
    {
        public override async Task<GitResult> RunAsync(
            string workingDirectory,
            IReadOnlyList<string> arguments,
            CancellationToken cancellationToken = default,
            TimeSpan? timeout = null,
            IReadOnlyDictionary<string, string>? extraEnvironment = null)
        {
            var result = await base.RunAsync(workingDirectory, arguments, cancellationToken, timeout, extraEnvironment);
            if (arguments.Count > 1 && arguments[0] == "stash" && arguments[1] == "push" && result.Success)
            {
                File.WriteAllText(Path.Combine(workingDirectory, "README.md"), "new concurrent change");
            }

            return result;
        }
    }

    private sealed class FailRelationProbe(bool timeout) : GitCli
    {
        public override Task<GitResult> RunAsync(
            string workingDirectory,
            IReadOnlyList<string> arguments,
            CancellationToken cancellationToken = default,
            TimeSpan? commandTimeout = null,
            IReadOnlyDictionary<string, string>? extraEnvironment = null)
        {
            if (arguments.Count > 0 && arguments[0] == "rev-list")
            {
                return Task.FromResult(timeout ? GitResult.Timeout() : GitResult.Fail("relation unavailable"));
            }

            return base.RunAsync(workingDirectory, arguments, cancellationToken, commandTimeout, extraEnvironment);
        }
    }
}
