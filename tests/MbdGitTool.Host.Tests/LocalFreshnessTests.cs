using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using MbdGitTool.Core.Contracts;
using MbdGitTool.Core.Domain;
using MbdGitTool.Core.Files;
using MbdGitTool.Core.Security;
using MbdGitTool.Host.Bridge;
using MbdGitTool.Host.Services;
using Microsoft.Data.Sqlite;

namespace MbdGitTool.Host.Tests;

public sealed class LocalFreshnessTests
{
    [Fact]
    public void FreshnessWorkspace_UsesIndependentTemporaryRootsAndRemovesReadOnlyFiles()
    {
        string secondBase;
        using (var first = new FreshnessWorkspace())
        using (var second = new FreshnessWorkspace())
        {
            var firstBase = Directory.GetParent(first.Root)!.FullName;
            secondBase = Directory.GetParent(second.Root)!.FullName;
            var expectedParent = Path.Combine(Path.GetTempPath(), "MbdGitToolTests");
            Assert.Equal(expectedParent, Directory.GetParent(firstBase)!.FullName, ignoreCase: true);
            Assert.Equal(expectedParent, Directory.GetParent(secondBase)!.FullName, ignoreCase: true);
            Assert.NotEqual(firstBase, secondBase);

            var readOnly = Path.Combine(first.Root, "readonly.txt");
            File.WriteAllText(readOnly, "fixture");
            File.SetAttributes(readOnly, File.GetAttributes(readOnly) | FileAttributes.ReadOnly);
            first.Dispose();
            Assert.False(Directory.Exists(firstBase));
            Assert.True(Directory.Exists(secondBase));
        }

        Assert.False(Directory.Exists(secondBase));
    }

    [Fact]
    public void OrdinaryFingerprint_RecordsExactlySixRealMetadataReads()
    {
        using var workspace = new FreshnessWorkspace();
        var repository = workspace.CreateRepository("Stats_Impl");
        var target = LocalFingerprintTarget.Create(repository);
        using var counter = new FingerprintStatCounter();

        _ = target.Read();

        Assert.Equal(6, counter.Count);
    }

    [Fact]
    public async Task ExternalGlobalExcludeChange_RefreshesUntrackedStatusInsteadOfRenewingOldSnapshot()
    {
        using var workspace = new FreshnessWorkspace();
        var git = new IsolatedExcludesGit(workspace);
        var repository = await git.CreateRepositoryAsync(workspace, "GlobalExclude_Impl");
        File.WriteAllText(Path.Combine(repository, "hidden.bin"), "untracked");
        var target = LocalFingerprintTarget.Create(repository);
        var before = target.Read();
        var clock = new AdjustableTimeProvider();
        using var snapshots = new SnapshotService(
            workspace.Config, new LocalScanner(git), new FakeWatcherFactory().Create, clock);
        var initial = await snapshots.RefreshAsync();
        Assert.False(initial.Freshness!.LocalStale);
        Assert.Equal(0, Repo(initial, "GlobalExclude")?.UntrackedCount);

        File.WriteAllText(git.ExcludesFile, "# No exclusions\n");
        var actual = await git.RunAsync(repository, new[] { "status", "--porcelain=v2", "--untracked-files=all" });
        Assert.True(actual.Success, actual.Stderr);
        Assert.Contains("? hidden.bin", actual.Stdout);
        Assert.Equal(before, target.Read());
        clock.Advance(TimeSpan.FromSeconds(20));
        await VerifyLocalAsync(snapshots);
        clock.Advance(TimeSpan.FromSeconds(11));

        Assert.False(snapshots.Current!.Freshness!.LocalStale);
        Assert.Equal(1, Repo(snapshots.Current, "GlobalExclude")?.UntrackedCount);
    }

    [Fact]
    public async Task ExternalGlobalConfigChange_RechecksTheEffectiveExcludeFile()
    {
        using var workspace = new FreshnessWorkspace();
        var git = new IsolatedExcludesGit(workspace);
        var repository = await git.CreateRepositoryAsync(workspace, "GlobalConfig_Impl");
        File.WriteAllText(Path.Combine(repository, "hidden.bin"), "untracked");
        using var snapshots = new SnapshotService(
            workspace.Config, new LocalScanner(git), new FakeWatcherFactory().Create);
        var initial = await snapshots.RefreshAsync();
        Assert.Equal(0, Repo(initial, "GlobalConfig")?.UntrackedCount);
        var replacement = Path.Combine(Directory.GetParent(workspace.Root)!.FullName, "replacement.ignore");
        File.WriteAllText(replacement, "# No exclusions\n");

        git.SetExcludesFile(replacement);
        var actual = await git.RunAsync(repository, new[] { "status", "--porcelain=v2", "--untracked-files=all" });
        Assert.True(actual.Success, actual.Stderr);
        Assert.Contains("? hidden.bin", actual.Stdout);
        await VerifyLocalAsync(snapshots);

        Assert.False(snapshots.Current!.Freshness!.LocalStale);
        Assert.Equal(1, Repo(snapshots.Current, "GlobalConfig")?.UntrackedCount);
    }

    [Fact]
    public async Task ExternalDefaultXdgExcludeChange_RefreshesUntrackedStatus()
    {
        using var workspace = new FreshnessWorkspace();
        var git = new IsolatedExcludesGit(workspace);
        git.SetGlobalConfig("");
        Directory.CreateDirectory(Path.GetDirectoryName(git.XdgExcludesFile)!);
        File.WriteAllText(git.XdgExcludesFile, "*.bin\n");
        var repository = await git.CreateRepositoryAsync(workspace, "DefaultExclude_Impl");
        File.WriteAllText(Path.Combine(repository, "hidden.bin"), "untracked");
        using var snapshots = new SnapshotService(
            workspace.Config, new LocalScanner(git), new FakeWatcherFactory().Create);
        var initial = await snapshots.RefreshAsync();
        Assert.Equal(0, Repo(initial, "DefaultExclude")?.UntrackedCount);

        File.WriteAllText(git.XdgExcludesFile, "# No exclusions\n");
        var actual = await git.RunAsync(repository, new[] { "status", "--porcelain=v2", "--untracked-files=all" });
        Assert.Contains("? hidden.bin", actual.Stdout);
        await VerifyLocalAsync(snapshots);

        Assert.False(snapshots.Current!.Freshness!.LocalStale);
        Assert.Equal(1, Repo(snapshots.Current, "DefaultExclude")?.UntrackedCount);
    }

    [Fact]
    public async Task GitWithoutConfigLocationVariables_TracksIsolatedGlobalExcludes()
    {
        using var workspace = new FreshnessWorkspace();
        var git = new IsolatedExcludesGit(workspace) { HideConfigLocationVariables = true };
        var repository = await git.CreateRepositoryAsync(workspace, "OlderGit_Impl");
        File.WriteAllText(Path.Combine(repository, "hidden.bin"), "untracked");
        using var snapshots = new SnapshotService(
            workspace.Config, new LocalScanner(git), new FakeWatcherFactory().Create);
        var initial = await snapshots.RefreshAsync();
        Assert.False(initial.Freshness!.LocalStale);
        Assert.Equal(0, Repo(initial, "OlderGit")?.UntrackedCount);

        File.WriteAllText(git.ExcludesFile, "# No exclusions\n");
        await VerifyLocalAsync(snapshots);

        Assert.False(snapshots.Current!.Freshness!.LocalStale);
        Assert.Equal(1, Repo(snapshots.Current, "OlderGit")?.UntrackedCount);
    }

    [Fact]
    public async Task InitiallyEmptyIncludedGlobalConfig_IsTrackedWhenItsContentsChange()
    {
        using var workspace = new FreshnessWorkspace();
        var git = new IsolatedExcludesGit(workspace);
        var included = Path.Combine(Directory.GetParent(workspace.Root)!.FullName, "included.gitconfig");
        File.WriteAllText(included, "");
        git.SetGlobalConfig($"[include]\n\tpath = \"{included.Replace('\\', '/')}\"\n");
        var repository = await git.CreateRepositoryAsync(workspace, "IncludedConfig_Impl");
        File.WriteAllText(Path.Combine(repository, "hidden.bin"), "untracked");
        using var snapshots = new SnapshotService(
            workspace.Config, new LocalScanner(git), new FakeWatcherFactory().Create);
        var initial = await snapshots.RefreshAsync();
        Assert.Equal(1, Repo(initial, "IncludedConfig")?.UntrackedCount);

        File.WriteAllText(included,
            $"[core]\n\texcludesFile = \"{git.ExcludesFile.Replace('\\', '/')}\"\n");
        var actual = await git.RunAsync(repository, new[] { "status", "--porcelain=v2", "--untracked-files=all" });
        Assert.DoesNotContain("? hidden.bin", actual.Stdout);
        await VerifyLocalAsync(snapshots);

        Assert.False(snapshots.Current!.Freshness!.LocalStale);
        Assert.Equal(0, Repo(snapshots.Current, "IncludedConfig")?.UntrackedCount);
    }

    [Fact]
    public async Task SymbolicBranchChange_ReevaluatesConditionalIncludeDependencies()
    {
        using var workspace = new FreshnessWorkspace();
        var git = new IsolatedExcludesGit(workspace);
        var basePath = Directory.GetParent(workspace.Root)!.FullName;
        var secondExclude = Path.Combine(basePath, "second.ignore");
        var included = Path.Combine(basePath, "branch.gitconfig");
        File.WriteAllText(secondExclude, "# No exclusions\n");
        File.WriteAllText(included,
            $"[core]\n\texcludesFile = \"{secondExclude.Replace('\\', '/')}\"\n");
        git.SetGlobalConfig(
            $"[core]\n\texcludesFile = \"{git.ExcludesFile.Replace('\\', '/')}\"\n" +
            $"[includeIf \"onbranch:second\"]\n\tpath = \"{included.Replace('\\', '/')}\"\n");
        var repository = await git.CreateRepositoryAsync(workspace, "ConditionalExclude_Impl");
        Assert.True((await git.RunAsync(repository, new[] { "branch", "first" })).Success);
        Assert.True((await git.RunAsync(repository, new[] { "branch", "second" })).Success);
        Assert.True((await git.RunAsync(repository,
            new[] { "symbolic-ref", "refs/heads/symbolic", "refs/heads/first" })).Success);
        Assert.True((await git.RunAsync(repository, new[] { "symbolic-ref", "HEAD", "refs/heads/symbolic" })).Success);
        File.WriteAllText(Path.Combine(repository, "hidden.bin"), "untracked");
        using var snapshots = new SnapshotService(
            workspace.Config, new LocalScanner(git), new FakeWatcherFactory().Create);
        var initial = await snapshots.RefreshAsync();
        Assert.Equal(0, Repo(initial, "ConditionalExclude")?.UntrackedCount);

        Assert.True((await git.RunAsync(repository,
            new[] { "symbolic-ref", "refs/heads/symbolic", "refs/heads/second" })).Success);
        await VerifyLocalAsync(snapshots, repository);
        if (snapshots.Current!.Freshness!.LocalStale)
        {
            Assert.Equal(0, Repo(snapshots.Current, "ConditionalExclude")?.UntrackedCount);
            await VerifyLocalAsync(snapshots);
        }
        Assert.Equal(1, Repo(snapshots.Current, "ConditionalExclude")?.UntrackedCount);
        File.WriteAllText(secondExclude, "*.bin\n");
        await VerifyLocalAsync(snapshots);

        Assert.False(snapshots.Current!.Freshness!.LocalStale);
        Assert.Equal(0, Repo(snapshots.Current, "ConditionalExclude")?.UntrackedCount);
    }

    [Fact]
    public async Task UnchangedConditionalInclude_DoesNotStartConfigProcessesForOrdinaryFileEdits()
    {
        using var workspace = new FreshnessWorkspace();
        var git = new IsolatedExcludesGit(workspace);
        var included = Path.Combine(Directory.GetParent(workspace.Root)!.FullName, "inactive.gitconfig");
        File.WriteAllText(included, "");
        git.SetGlobalConfig($"[includeIf \"onbranch:not-current\"]\n\tpath = \"{included.Replace('\\', '/')}\"\n");
        var repository = await git.CreateRepositoryAsync(workspace, "ConditionalReuse_Impl");
        using var snapshots = new SnapshotService(
            workspace.Config, new LocalScanner(git), new FakeWatcherFactory().Create);
        await snapshots.RefreshAsync();
        var queries = git.ConfigurationQueries;

        File.WriteAllText(Path.Combine(repository, "tracked.txt"), "changed");
        await VerifyLocalAsync(snapshots, repository);

        Assert.Equal(1, Repo(snapshots.Current, "ConditionalReuse")?.DirtyCount);
        Assert.Equal(queries, git.ConfigurationQueries);
    }

    [Fact]
    public async Task ExternalPerRepositoryExcludeChange_RescansOnlyTheAffectedRepository()
    {
        using var workspace = new FreshnessWorkspace();
        var git = new IsolatedExcludesGit(workspace);
        var first = await git.CreateRepositoryAsync(workspace, "FirstExclude_Impl");
        var second = await git.CreateRepositoryAsync(workspace, "SecondExclude_Impl");
        var firstExclude = Path.Combine(Directory.GetParent(workspace.Root)!.FullName, "first.ignore");
        var secondExclude = Path.Combine(Directory.GetParent(workspace.Root)!.FullName, "second.ignore");
        File.WriteAllText(firstExclude, "*.bin\n");
        File.WriteAllText(secondExclude, "*.bin\n");
        Assert.True((await git.RunAsync(first, new[] { "config", "--local", "core.excludesFile", firstExclude })).Success);
        Assert.True((await git.RunAsync(second, new[] { "config", "--local", "core.excludesFile", secondExclude })).Success);
        File.WriteAllText(Path.Combine(first, "hidden.bin"), "first");
        File.WriteAllText(Path.Combine(second, "hidden.bin"), "second");
        using var snapshots = new SnapshotService(
            workspace.Config, new LocalScanner(git), new FakeWatcherFactory().Create);
        var initial = await snapshots.RefreshAsync();
        Assert.Equal(0, Repo(initial, "FirstExclude")?.UntrackedCount);
        Assert.Equal(0, Repo(initial, "SecondExclude")?.UntrackedCount);
        git.ClearStatusPaths();

        File.WriteAllText(firstExclude, "# No exclusions\n");
        await VerifyLocalAsync(snapshots);

        Assert.Equal(1, Repo(snapshots.Current, "FirstExclude")?.UntrackedCount);
        Assert.Equal(0, Repo(snapshots.Current, "SecondExclude")?.UntrackedCount);
        Assert.Equal(first, Assert.Single(git.StatusPaths), ignoreCase: true);
    }

    [Fact]
    public async Task HardLinkedRepositoryExcludeChangedOutsideWorkspace_IsNotTreatedAsWatcherCovered()
    {
        using var workspace = new FreshnessWorkspace();
        var git = new IsolatedExcludesGit(workspace);
        var repository = await git.CreateRepositoryAsync(workspace, "LinkedExclude_Impl");
        var linked = Path.Combine(repository, ".git", "info", "linked.ignore");
        Assert.True(CreateHardLink(linked, git.ExcludesFile, IntPtr.Zero),
            $"CreateHardLink failed: {Marshal.GetLastWin32Error()}");
        Assert.True((await git.RunAsync(repository, new[] { "config", "--local", "core.excludesFile", linked })).Success);
        File.WriteAllText(Path.Combine(repository, "hidden.bin"), "untracked");
        using var snapshots = new SnapshotService(
            workspace.Config, new LocalScanner(git), new FakeWatcherFactory().Create);
        var initial = await snapshots.RefreshAsync();
        Assert.Equal(0, Repo(initial, "LinkedExclude")?.UntrackedCount);

        File.WriteAllText(git.ExcludesFile, "# No exclusions\n");
        await VerifyLocalAsync(snapshots);

        Assert.False(snapshots.Current!.Freshness!.LocalStale);
        Assert.Equal(1, Repo(snapshots.Current, "LinkedExclude")?.UntrackedCount);
    }

    [Fact]
    public async Task ExcludeChangesDuringStatus_DoNotPublishInconsistentFactsAsFresh()
    {
        using var workspace = new FreshnessWorkspace();
        var git = new IsolatedExcludesGit(workspace);
        var repository = await git.CreateRepositoryAsync(workspace, "ExcludeRace_Impl");
        File.WriteAllText(Path.Combine(repository, "hidden.bin"), "untracked");
        using var snapshots = new SnapshotService(
            workspace.Config, new LocalScanner(git), new FakeWatcherFactory().Create);
        var initial = await snapshots.RefreshAsync();
        Assert.Equal(0, Repo(initial, "ExcludeRace")?.UntrackedCount);
        git.BlockNextStatus();

        var refresh = VerifyLocalAsync(snapshots, repository);
        try
        {
            await git.StatusBlocked.Task.WaitAsync(TimeSpan.FromSeconds(10));
            File.WriteAllText(git.ExcludesFile, "# No exclusions\n");
        }
        finally
        {
            git.ReleaseStatus();
        }
        await refresh;

        Assert.True(snapshots.Current!.Freshness!.LocalStale);
        Assert.True(Repo(snapshots.Current, "ExcludeRace")!.IsStale);
        Assert.Equal(0, Repo(snapshots.Current, "ExcludeRace")?.UntrackedCount);
        await VerifyLocalAsync(snapshots);
        Assert.False(snapshots.Current!.Freshness!.LocalStale);
        Assert.Equal(1, Repo(snapshots.Current, "ExcludeRace")?.UntrackedCount);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DetectedExternalExcludeChange_IsStaleWhileItsRescanIsPending(bool manual)
    {
        using var workspace = new FreshnessWorkspace();
        var git = new IsolatedExcludesGit(workspace);
        var repository = await git.CreateRepositoryAsync(workspace, "PendingExclude_Impl");
        var unaffected = await git.CreateRepositoryAsync(workspace, "UnaffectedExclude_Impl");
        var unaffectedExclude = Path.Combine(Directory.GetParent(workspace.Root)!.FullName, "unaffected.ignore");
        File.WriteAllText(unaffectedExclude, "*.bin\n");
        Assert.True((await git.RunAsync(unaffected,
            new[] { "config", "--local", "core.excludesFile", unaffectedExclude })).Success);
        File.WriteAllText(Path.Combine(repository, "hidden.bin"), "untracked");
        File.WriteAllText(Path.Combine(unaffected, "hidden.bin"), "untracked");
        using var snapshots = new SnapshotService(
            workspace.Config, new LocalScanner(git), new FakeWatcherFactory().Create);
        var initial = await snapshots.RefreshAsync();
        Assert.False(initial.Freshness!.LocalStale);
        Assert.Equal(0, Repo(initial, "PendingExclude")?.UntrackedCount);
        git.BlockNextStatus();
        File.WriteAllText(git.ExcludesFile, "# No exclusions\n");

        Task refresh = manual ? snapshots.RefreshAsync() : VerifyLocalAsync(snapshots);
        try
        {
            await git.StatusBlocked.Task.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.True(snapshots.Current!.Freshness!.LocalStale);
            Assert.True(Repo(snapshots.Current, "PendingExclude")!.IsStale);
            Assert.False(Repo(snapshots.Current, "UnaffectedExclude")!.IsStale);
            Assert.Equal(0, Repo(snapshots.Current, "PendingExclude")?.UntrackedCount);
        }
        finally
        {
            git.ReleaseStatus();
            await refresh;
        }

        Assert.False(snapshots.Current!.Freshness!.LocalStale);
        Assert.Equal(1, Repo(snapshots.Current, "PendingExclude")?.UntrackedCount);
    }

    [Fact]
    public async Task UnreadableExternalGlobalExclude_MarksStaleAndRecovers()
    {
        using var workspace = new FreshnessWorkspace();
        var git = new IsolatedExcludesGit(workspace);
        var repository = await git.CreateRepositoryAsync(workspace, "UnavailableExclude_Impl");
        File.WriteAllText(Path.Combine(repository, "hidden.bin"), "untracked");
        var clock = new AdjustableTimeProvider();
        using var snapshots = new SnapshotService(
            workspace.Config, new LocalScanner(git), new FakeWatcherFactory().Create, clock);
        var initial = await snapshots.RefreshAsync();
        Assert.False(initial.Freshness!.LocalStale);
        Assert.Equal(0, Repo(initial, "UnavailableExclude")?.UntrackedCount);

        using (new FileStream(git.ExcludesFile, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            clock.Advance(TimeSpan.FromSeconds(16));
            await EventuallyAsync(() => snapshots.Current!.Freshness!.LocalStale, 6000);
            Assert.Equal(0, Repo(snapshots.Current, "UnavailableExclude")?.UntrackedCount);
        }

        clock.Advance(TimeSpan.FromSeconds(16));
        await EventuallyAsync(() => snapshots.Current!.Freshness!.LocalStale == false, 10000);
        Assert.Equal(0, Repo(snapshots.Current, "UnavailableExclude")?.UntrackedCount);
    }

    [Fact]
    public void WorktreeSixPrimaryStats_DoNotDetectExternalUpstreamRefUpdates()
    {
        using var workspace = new FreshnessWorkspace();
        var source = workspace.CreateSourceRepository("source");
        TestGit.Run(source, "remote", "add", "origin", "https://example.test/team/Fingerprint_Impl.git");
        var worktree = Path.Combine(workspace.Root, "Fingerprint_Impl");
        TestGit.Run(source, "worktree", "add", "-b", "fingerprint-branch", worktree);
        TestGit.Run(source, "update-ref", "refs/remotes/origin/fingerprint-branch", "HEAD");
        TestGit.Run(worktree, "branch", "--set-upstream-to=origin/fingerprint-branch", "fingerprint-branch");
        File.WriteAllText(Path.Combine(source, "tracked.txt"), "new upstream commit");
        TestGit.CommitAll(source, "advance source");
        var target = LocalFingerprintTarget.Create(worktree, new RepoFacts
        {
            Branch = "fingerprint-branch",
            UpstreamRef = "refs/remotes/origin/fingerprint-branch"
        });
        var primaryBefore = target.Read();
        var supplementalBefore = target.ReadWorktreeSupplement();

        TestGit.Run(source, "update-ref", "refs/remotes/origin/fingerprint-branch", "HEAD");

        Assert.Equal(primaryBefore, target.Read());
        Assert.NotEqual(supplementalBefore, target.ReadWorktreeSupplement());
    }

    [Fact]
    public async Task DetachedTagScan_UsesAtMostFourGitInvocationsWithoutLosingNestedTag()
    {
        using var workspace = new FreshnessWorkspace();
        var repository = workspace.CreateRepository("Tags_Impl");
        TestGit.Run(repository, "tag", "-a", "parent", "-m", "parent");
        TestGit.Run(repository, "tag", "-a", "nested", "-m", "nested", "parent");
        TestGit.Run(repository, "tag", "-d", "parent");
        File.WriteAllText(Path.Combine(repository, "tracked.txt"), "another commit");
        TestGit.CommitAll(repository, "another commit");
        TestGit.Run(repository, "tag", "elsewhere");
        TestGit.Run(repository, "checkout", "--detach", "-q", "nested");
        var expected = TestGit.Capture(repository, "tag", "--points-at", "HEAD")
            .Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(name => name.Trim()).OrderBy(name => name, StringComparer.Ordinal).ToArray();
        var git = new GitProcessAccounting();

        var scan = await new LocalScanner(git).ScanDirectoriesAsync(
            workspace.Root, workspace.Config, new[] { repository });

        var facts = Assert.Single(scan.Repos).Facts;
        Assert.Equal(HeadKind.DetachedTag, facts.HeadKind);
        Assert.Equal(expected, facts.TagsAtHead.OrderBy(name => name, StringComparer.Ordinal));
        Assert.Equal(new[] { "elsewhere", "nested" }, facts.LocalTags);
        Assert.True(git.Measurements.Count <= 4,
            $"Observed {git.Measurements.Count} real Git invocations and " +
            $"{git.Measurements.Sum(item => item.TotalProcesses)} OS processes.");
    }

    [Fact]
    public async Task DetachedTagScan_PreservesGitConfiguredOrderForMultipleTags()
    {
        using var workspace = new FreshnessWorkspace();
        var repository = workspace.CreateRepository("MultipleTags_Impl");
        TestGit.Run(repository, "tag", "v1.2");
        TestGit.Run(repository, "tag", "v1.10");
        TestGit.Run(repository, "config", "tag.sort", "-version:refname");
        TestGit.Run(repository, "checkout", "--detach", "-q");
        var expected = TestGit.Capture(repository, "tag", "--points-at", "HEAD")
            .Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(name => name.Trim()).ToArray();

        var scan = await new LocalScanner().ScanDirectoriesAsync(
            workspace.Root, workspace.Config, new[] { repository });

        Assert.Equal(new[] { "v1.10", "v1.2" }, expected);
        Assert.Equal(expected, Assert.Single(scan.Repos).Facts.TagsAtHead);
    }

    [Fact]
    public async Task DirectRepositoryScan_UsesAtMostThreeGitInvocationsAndHonorsUrlRewriting()
    {
        using var workspace = new FreshnessWorkspace();
        var repository = workspace.CreateRepository("Origin_Impl");
        TestGit.Run(repository, "config", "url.https://example.test/.insteadOf", "alias:");
        TestGit.Run(repository, "remote", "set-url", "origin", "alias:team/Origin_Impl.git");
        var config = workspace.Config with { GiteaBaseUrl = "https://example.test", GiteaOrg = "team" };
        var git = new GitProcessAccounting();

        var scan = await new LocalScanner(git).ScanDirectoriesAsync(
            workspace.Root, config, new[] { repository });

        var facts = Assert.Single(scan.Repos).Facts;
        Assert.True(facts.IsValidRepo);
        Assert.NotNull(facts.HeadSha);
        Assert.True(git.Measurements.Count <= 3,
            $"Observed {git.Measurements.Count} real Git invocations and " +
            $"{git.Measurements.Sum(item => item.TotalProcesses)} OS processes.");
    }

    [Fact]
    public async Task DirectRepositoryScan_RejectsGitWorktreeOutsideCandidateDirectory()
    {
        using var workspace = new FreshnessWorkspace();
        var repository = workspace.CreateRepository("WrongRoot_Impl");
        var outside = workspace.CreateSourceRepository("outside");
        TestGit.Run(repository, "config", "core.worktree", outside);
        Assert.False(SamePath(repository, TestGit.Capture(repository, "rev-parse", "--show-toplevel")));
        var git = new GitProcessAccounting();

        var scan = await new LocalScanner(git).ScanDirectoriesAsync(
            workspace.Root, workspace.Config, new[] { repository });

        Assert.False(Assert.Single(scan.Repos).Facts.IsValidRepo);
        Assert.All(git.Measurements, item => Assert.True(SamePath(repository, item.Repository)));
    }

    [Fact]
    public async Task DirectRepositoryScan_FallsBackWhenRepositoryTraceIsUnavailable()
    {
        using var workspace = new FreshnessWorkspace();
        var repository = workspace.CreateRepository("TraceFallback_Impl");
        var git = new TraceStrippingGit();

        var scan = await new LocalScanner(git).ScanDirectoriesAsync(
            workspace.Root, workspace.Config, new[] { repository });

        Assert.True(Assert.Single(scan.Repos).Facts.IsValidRepo);
        Assert.True(git.TopLevelChecks > 0);
    }

    internal sealed class FingerprintStatCounter : IDisposable
    {
        private readonly MeterListener _listener = new();
        private readonly int _threadId = Environment.CurrentManagedThreadId;
        private long _count;

        public FingerprintStatCounter()
        {
            _listener.InstrumentPublished = (instrument, listener) =>
            {
                if (instrument.Meter.Name == "MbdGitTool.LocalFreshness"
                    && instrument.Name == "local.fingerprint.stat_reads")
                    listener.EnableMeasurementEvents(instrument);
            };
            _listener.SetMeasurementEventCallback<long>((_, value, _, _) =>
            {
                if (Environment.CurrentManagedThreadId == _threadId) Interlocked.Add(ref _count, value);
            });
            _listener.Start();
        }

        public long Count => Interlocked.Read(ref _count);
        public void Dispose() => _listener.Dispose();
    }

    private sealed class TraceStrippingGit : GitCli
    {
        private int _topLevelChecks;
        public int TopLevelChecks => Volatile.Read(ref _topLevelChecks);

        public override async Task<GitResult> RunAsync(
            string workingDirectory,
            IReadOnlyList<string> arguments,
            CancellationToken cancellationToken = default,
            TimeSpan? timeout = null,
            IReadOnlyDictionary<string, string>? extraEnvironment = null)
        {
            if (arguments[0] == "rev-parse" && arguments.Contains("--show-toplevel"))
                Interlocked.Increment(ref _topLevelChecks);
            var result = await base.RunAsync(workingDirectory, arguments, cancellationToken, timeout, extraEnvironment);
            return arguments[0] == "remote" && arguments.Contains("get-url")
                ? result with { Stderr = string.Empty }
                : result;
        }
    }

    [Fact]
    public async Task SnapshotPublication_NotifiesForManualIncrementalAndExpiredSnapshots()
    {
        using var workspace = new FreshnessWorkspace();
        var repository = workspace.CreateRepository("Published_Impl");
        var factory = new FakeWatcherFactory();
        var clock = new AdjustableTimeProvider();
        using var snapshots = new SnapshotService(workspace.Config, null, factory.Create, clock);
        var published = new ConcurrentQueue<SnapshotDto>();
        SubscribeToSnapshots(snapshots, published.Enqueue);

        var initial = await snapshots.RefreshAsync();
        await EventuallyAsync(() => published.Any(item => ReferenceEquals(item, initial)));

        var changed = Path.Combine(repository, "tracked.txt");
        File.WriteAllText(changed, "changed");
        factory.Latest!.Emit(changed);
        await EventuallyAsync(() => published.Any(item => Repo(item, "Published")?.DirtyCount == 1));

        clock.Advance(TimeSpan.FromSeconds(30));
        var expired = snapshots.Current!;
        Assert.True(expired.Freshness!.LocalStale);
        await EventuallyAsync(() => published.Any(item => ReferenceEquals(item, expired)));

        var refreshed = await snapshots.RefreshAsync();
        Assert.False(refreshed.Freshness!.LocalStale);
        await EventuallyAsync(() => published.Any(item => ReferenceEquals(item, refreshed)));
        var events = published.ToArray();
        Assert.True(Array.IndexOf(events, initial) < Array.IndexOf(events, expired));
        Assert.True(Array.IndexOf(events, expired) < Array.IndexOf(events, refreshed));
    }

    [Fact]
    public async Task Router_PublishesLocalStalenessWithoutWaitingForARefresh()
    {
        using var workspace = new FreshnessWorkspace();
        workspace.CreateRepository("Published_Impl");
        var factory = new FakeWatcherFactory();
        var clock = new AdjustableTimeProvider();
        var config = workspace.RouterConfig();
        using var snapshots = new SnapshotService(config, null, factory.Create, clock);
        using var router = new HostCommandRouter(config, snapshots);
        await router.StartupRetention;
        var delivered = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        router.EventSink = payload =>
        {
            var message = JsonSerializer.SerializeToElement(payload);
            if (message.TryGetProperty("event", out var name) && name.GetString() == "LOCAL_FRESHNESS_STALE")
                delivered.TrySetResult(message);
        };

        await snapshots.RefreshAsync();
        clock.Advance(TimeSpan.FromSeconds(30));
        var expired = snapshots.Current!;

        Assert.True(expired.Freshness!.LocalStale);
        Assert.Same(delivered.Task, await Task.WhenAny(delivered.Task, Task.Delay(TimeSpan.FromSeconds(2))));
        Assert.Equal(expired.GeneratedAt, (await delivered.Task).GetProperty("generatedAt").GetString());
    }

    [Fact]
    public async Task SnapshotPublication_BlockingSubscriberDoesNotBlockStateOrRefresh()
    {
        using var workspace = new FreshnessWorkspace();
        workspace.CreateRepository("Blocking_Impl");
        var factory = new FakeWatcherFactory();
        using var snapshots = new SnapshotService(workspace.Config, null, factory.Create);
        using var release = new ManualResetEventSlim();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var exited = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var stateReadable = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        SubscribeToSnapshots(snapshots, _ =>
        {
            entered.TrySetResult();
            try
            {
                stateReadable.TrySetResult(Task.Run(() => snapshots.Index).Wait(TimeSpan.FromSeconds(3)));
                release.Wait(TimeSpan.FromSeconds(10));
            }
            finally
            {
                exited.TrySetResult();
            }
        });

        var refresh = snapshots.RefreshAsync();
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
            await refresh.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.True(await stateReadable.Task.WaitAsync(TimeSpan.FromSeconds(5)));
            snapshots.Invalidate();
            Assert.True(snapshots.Current!.Freshness!.LocalStale);
        }
        finally
        {
            release.Set();
            await exited.Task.WaitAsync(TimeSpan.FromSeconds(5));
        }
    }

    [Fact]
    public async Task SnapshotPublication_ThrowingSubscriberDoesNotPreventOtherSubscribers()
    {
        using var workspace = new FreshnessWorkspace();
        workspace.CreateRepository("Subscriber_Impl");
        var factory = new FakeWatcherFactory();
        using var snapshots = new SnapshotService(workspace.Config, null, factory.Create);
        var delivered = new TaskCompletionSource<SnapshotDto>(TaskCreationOptions.RunContinuationsAsynchronously);
        SubscribeToSnapshots(snapshots, _ => throw new InvalidOperationException("subscriber failure"));
        SubscribeToSnapshots(snapshots, snapshot => delivered.TrySetResult(snapshot));

        var result = await snapshots.RefreshAsync();

        Assert.Same(result, await delivered.Task.WaitAsync(TimeSpan.FromSeconds(5)));
    }

    [Fact]
    public async Task SnapshotPublication_DisposeDropsQueuedEventsWithoutWaitingForSubscriber()
    {
        using var workspace = new FreshnessWorkspace();
        workspace.CreateRepository("Disposal_Impl");
        var factory = new FakeWatcherFactory();
        using var snapshots = new SnapshotService(workspace.Config, null, factory.Create);
        using var release = new ManualResetEventSlim();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var exited = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        SubscribeToSnapshots(snapshots, _ =>
        {
            Interlocked.Increment(ref calls);
            entered.TrySetResult();
            try { release.Wait(TimeSpan.FromSeconds(10)); }
            finally { exited.TrySetResult(); }
        });

        try
        {
            await snapshots.RefreshAsync();
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            snapshots.Invalidate();
            await Task.Run(snapshots.Dispose).WaitAsync(TimeSpan.FromSeconds(5));
        }
        finally
        {
            release.Set();
            await exited.Task.WaitAsync(TimeSpan.FromSeconds(5));
        }

        await Task.Delay(300);
        Assert.Equal(1, Volatile.Read(ref calls));
    }

    private static void SubscribeToSnapshots(SnapshotService snapshots, Action<SnapshotDto> handler)
        => snapshots.SnapshotPublished += handler;

    [Theory]
    [InlineData(false, "local", 0)]
    [InlineData(true, "local+gitea", 1)]
    public async Task RemoteSync_ExplicitHttpOptInControlsCredentialTransmission(
        bool allowed, string expectedSource, int expectedRequests)
    {
        using var workspace = new FreshnessWorkspace();
        using var handler = new FakeRemoteHandler(HttpStatusCode.OK);
        using var http = new HttpClient(handler);
        var config = workspace.Config with
        {
            GiteaBaseUrl = "http://example.invalid",
            GiteaOrg = "team",
            GiteaToken = "fake-credential",
            AllowInsecureHttp = allowed
        };
        using var snapshots = new SnapshotService(config, null, http);

        var snapshot = await snapshots.RefreshAsync();

        Assert.Equal(expectedSource, snapshot.Source);
        Assert.Equal(expectedRequests, handler.Requests);
        Assert.Equal(allowed, handler.SawFakeCredential);
        Assert.DoesNotContain("fake-credential", snapshot.Error ?? string.Empty, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(200, RemoteSyncStatus.Success, null)]
    [InlineData(401, RemoteSyncStatus.AuthenticationFailure, 401)]
    [InlineData(403, RemoteSyncStatus.AuthenticationFailure, 403)]
    [InlineData(500, RemoteSyncStatus.Failure, 500)]
    [InlineData(-1, RemoteSyncStatus.Failure, null)]
    public async Task RemoteSync_PublishesSuccessAuthenticationAndOtherFailures(
        int response, RemoteSyncStatus expectedStatus, int? expectedCode)
    {
        using var workspace = new FreshnessWorkspace();
        using var handler = new FakeRemoteHandler(response < 0 ? null : (HttpStatusCode)response);
        using var http = new HttpClient(handler);
        var config = workspace.Config with
        {
            GiteaBaseUrl = "https://example.invalid",
            GiteaOrg = "team",
            GiteaToken = "fake-credential"
        };
        using var snapshots = new SnapshotService(config, null, http);
        var delivered = new TaskCompletionSource<RemoteSyncOutcome>(TaskCreationOptions.RunContinuationsAsynchronously);
        snapshots.RemoteSyncCompleted += outcome => delivered.TrySetResult(outcome);

        await snapshots.RefreshAsync();

        var outcome = await delivered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(expectedStatus, outcome.Status);
        Assert.Equal(expectedCode, outcome.HttpStatusCode);
        Assert.Equal(response == 403 ? 3 : 1, handler.Requests);
    }

    [Fact]
    public async Task RemoteSync_ReportsSuccessWhenForbiddenDiscoveryFallsBackSuccessfully()
    {
        using var workspace = new FreshnessWorkspace();
        using var handler = new FakeRemoteHandler(HttpStatusCode.Forbidden, HttpStatusCode.NotFound, HttpStatusCode.OK);
        using var http = new HttpClient(handler);
        var config = workspace.Config with { GiteaBaseUrl = "https://example.invalid", GiteaOrg = "team" };
        using var snapshots = new SnapshotService(config, null, http);
        var delivered = new TaskCompletionSource<RemoteSyncOutcome>(TaskCreationOptions.RunContinuationsAsynchronously);
        snapshots.RemoteSyncCompleted += outcome => delivered.TrySetResult(outcome);

        var snapshot = await snapshots.RefreshAsync();

        var outcome = await delivered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(RemoteSyncStatus.Success, outcome.Status);
        Assert.Equal("local+gitea", snapshot.Source);
        Assert.Equal(3, handler.Requests);
    }

    [Fact]
    public async Task RemoteSync_SubscriberCanPersistFailureAndRecoveryNotifications()
    {
        using var workspace = new FreshnessWorkspace();
        var databasePath = Path.Combine(workspace.Root, "notifications.db");
        var database = new AuditDatabase(databasePath);
        Assert.True(database.Initialize());
        var store = new NotificationStore(database);
        var notifications = new NotificationService(store);
        using var handler = new FakeRemoteHandler(
            HttpStatusCode.Unauthorized, HttpStatusCode.Unauthorized, HttpStatusCode.OK,
            HttpStatusCode.Unauthorized, HttpStatusCode.InternalServerError);
        using var http = new HttpClient(handler);
        var config = workspace.Config with { GiteaBaseUrl = "https://example.invalid", GiteaOrg = "team" };
        using var snapshots = new SnapshotService(config, null, http);
        var delivered = new ConcurrentQueue<RemoteSyncOutcome>();
        snapshots.RemoteSyncCompleted += outcome =>
        {
            if (outcome.Status == RemoteSyncStatus.Success) notifications.ObserveRemoteSuccess();
            else notifications.ObserveRemoteFailure(outcome.Status == RemoteSyncStatus.AuthenticationFailure);
            delivered.Enqueue(outcome);
        };

        try
        {
            for (var index = 0; index < 5; index++)
            {
                await snapshots.RefreshAsync();
                var count = index + 1;
                await EventuallyAsync(() => delivered.Count >= count);
            }

            var reopened = new AuditDatabase(databasePath);
            Assert.True(reopened.Initialize());
            var page = new NotificationStore(reopened).GetPage(20, 0);
            Assert.Equal(3, page.Total);
            Assert.Equal("远程同步", page.Items[0].Type);
            Assert.Equal("认证", page.Items[1].Type);
            Assert.Equal("认证", page.Items[2].Type);
        }
        finally
        {
            snapshots.Dispose();
            using var connection = database.OpenConnection();
            SqliteConnection.ClearPool(connection);
        }
    }

    [Fact]
    public async Task RemoteSync_ObsoleteOutcomeIsNotPublishedAfterInvalidation()
    {
        using var workspace = new FreshnessWorkspace();
        using var handler = new PausedRemoteHandler(pauseRequest: 2);
        using var http = new HttpClient(handler);
        var config = workspace.Config with { GiteaBaseUrl = "https://example.invalid", GiteaOrg = "team" };
        using var snapshots = new SnapshotService(config, null, http);
        var delivered = new ConcurrentQueue<RemoteSyncOutcome>();
        snapshots.RemoteSyncCompleted += delivered.Enqueue;
        await snapshots.RefreshAsync();
        await EventuallyAsync(() => delivered.Count == 1);

        var refresh = snapshots.RefreshAsync();
        await handler.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        snapshots.Invalidate();
        handler.Release.TrySetResult(HttpStatusCode.Unauthorized);
        await refresh.WaitAsync(TimeSpan.FromSeconds(10));
        await EventuallyAsync(() => delivered.Count >= 2);

        Assert.All(delivered, outcome => Assert.Equal(RemoteSyncStatus.Success, outcome.Status));
        Assert.True(handler.Requests >= 3);
    }

    [Fact]
    public async Task RemoteSync_CancellationDoesNotPublishAFailure()
    {
        using var workspace = new FreshnessWorkspace();
        using var handler = new PausedRemoteHandler(pauseRequest: 1);
        using var http = new HttpClient(handler);
        var config = workspace.Config with { GiteaBaseUrl = "https://example.invalid", GiteaOrg = "team" };
        using var snapshots = new SnapshotService(config, null, http);
        using var cancellation = new CancellationTokenSource();
        var delivered = new ConcurrentQueue<RemoteSyncOutcome>();
        snapshots.RemoteSyncCompleted += delivered.Enqueue;

        var refresh = snapshots.RefreshAsync(cancellation.Token);
        await handler.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => refresh);
        await Task.Delay(300);

        Assert.Empty(delivered);
    }

    private sealed class FakeRemoteHandler : HttpMessageHandler
    {
        private readonly ConcurrentQueue<HttpStatusCode?> _responses;
        private readonly HttpStatusCode? _last;
        private int _requests;
        private int _sawFakeCredential;

        public FakeRemoteHandler(params HttpStatusCode?[] responses)
        {
            _responses = new ConcurrentQueue<HttpStatusCode?>(responses);
            _last = responses.Last();
        }

        public int Requests => Volatile.Read(ref _requests);
        public bool SawFakeCredential => Volatile.Read(ref _sawFakeCredential) != 0;

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _requests);
            if (request.Headers.Authorization is { Scheme: "token", Parameter: "fake-credential" })
                Interlocked.Exchange(ref _sawFakeCredential, 1);
            if (!_responses.TryDequeue(out var response)) response = _last;
            if (response is null) throw new HttpRequestException("fake offline failure");
            var body = request.RequestUri!.AbsolutePath.EndsWith("/repos/search", StringComparison.Ordinal)
                ? "{\"data\":[]}" : "[]";
            return Task.FromResult(new HttpResponseMessage(response.Value) { Content = new StringContent(body) });
        }
    }

    private sealed class PausedRemoteHandler(int pauseRequest) : HttpMessageHandler
    {
        private int _requests;
        public int Requests => Volatile.Read(ref _requests);
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource<HttpStatusCode> Release { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var response = HttpStatusCode.OK;
            if (Interlocked.Increment(ref _requests) == pauseRequest)
            {
                Started.TrySetResult();
                response = await Release.Task.WaitAsync(cancellationToken);
            }

            return new HttpResponseMessage(response) { Content = new StringContent("[]") };
        }
    }

    [Fact]
    public async Task WorkspaceChange_UpdatesOnlyTheChangedDirectRepository()
    {
        using var workspace = new FreshnessWorkspace();
        var changed = workspace.CreateRepository("First_Impl");
        var unchanged = workspace.CreateRepository("Second_Impl");
        var git = new ObservedGit();
        var watcher = new RecordingWatcherFactory();
        using var snapshots = new SnapshotService(workspace.Config, new LocalScanner(git), watcher.Create);
        await snapshots.RefreshAsync();
        git.Clear();
        watcher.Clear();

        File.WriteAllText(Path.Combine(changed, "tracked.txt"), "changed");
        await EventuallyAsync(() => Repo(snapshots.Current, "First")?.DirtyCount == 1);

        Assert.Contains(git.StatusPaths, path => SamePath(path, changed));
        Assert.True(git.StatusPaths.All(path => !SamePath(path, unchanged)),
            $"Unchanged repository was scanned; watcher events: {string.Join(", ", watcher.Paths)}");
        Assert.Equal(0, Repo(snapshots.Current, "Second")?.DirtyCount);
        Assert.Same(snapshots.Current, snapshots.Index.Snapshot);
    }

    [Fact]
    public async Task RefLogDirectoryNotifications_DoNotRescanAnUnchangedRepository()
    {
        using var workspace = new FreshnessWorkspace();
        var changed = workspace.CreateFakeRepository("ActualChange_Impl");
        var unchanged = workspace.CreateFakeRepository("RefLogNoise_Impl");
        var reflogDirectory = Path.Combine(unchanged, ".git", "logs", "refs", "heads");
        Directory.CreateDirectory(reflogDirectory);
        var git = new ConcurrentStatusGit();
        var factory = new FakeWatcherFactory();
        using var snapshots = new SnapshotService(workspace.Config, new LocalScanner(git), factory.Create);
        await snapshots.RefreshAsync();
        git.ResetPeak();

        File.WriteAllText(Path.Combine(changed, "changed.txt"), "new");
        factory.Latest!.Emit(reflogDirectory);
        factory.Latest.Emit(Path.Combine(changed, "changed.txt"));
        await EventuallyAsync(() => Repo(snapshots.Current, "ActualChange")?.UntrackedCount == 1);

        Assert.Contains(git.StatusPaths, path => SamePath(path, changed));
        Assert.DoesNotContain(git.StatusPaths, path => SamePath(path, unchanged));
    }

    [Fact]
    public async Task ExternalCommit_UpdatesTheDirectRepositoryWithinTenSeconds()
    {
        using var workspace = new FreshnessWorkspace();
        var repository = workspace.CreateRepository("ExternalCommit_Impl");
        using var snapshots = new SnapshotService(workspace.Config);
        var baseline = await snapshots.RefreshAsync();
        var previousHead = Repo(baseline, "ExternalCommit")!.HeadSha;

        TestGit.Run(repository, "commit", "--allow-empty", "-q", "-m", "external commit", "--no-gpg-sign");

        await EventuallyAsync(() => Repo(snapshots.Current, "ExternalCommit")?.HeadSha != previousHead, 10000);
    }

    [Fact]
    public async Task NestedRepositoryEvents_RefreshTheDirectParentWithoutScanningTheNestedRepository()
    {
        using var workspace = new FreshnessWorkspace();
        var parent = workspace.CreateRepository("Parent_Impl");
        var git = new ObservedGit();
        using var snapshots = new SnapshotService(workspace.Config, new LocalScanner(git));
        await snapshots.RefreshAsync();
        git.Clear();

        var nested = Path.Combine(parent, "Nested_Impl");
        TestGit.InitRepo(nested);
        File.WriteAllText(Path.Combine(nested, "nested.txt"), "new");
        await EventuallyAsync(() => Repo(snapshots.Current, "Parent")?.UntrackedCount > 0);

        Assert.Contains(git.StatusPaths, path => SamePath(path, parent));
        Assert.DoesNotContain(git.StatusPaths, path => SamePath(path, nested));
        Assert.DoesNotContain(snapshots.Current!.Components, c => c.ComponentId == "Nested");
    }

    [Fact]
    public async Task DirectWorktreeFileChange_IsPublishedWithoutManualRefresh()
    {
        using var workspace = new FreshnessWorkspace();
        var source = workspace.CreateSourceRepository("source");
        TestGit.Run(source, "remote", "add", "origin", "https://example.test/team/Worktree_Impl.git");
        var worktree = Path.Combine(workspace.Root, "Worktree_Impl");
        TestGit.Run(source, "worktree", "add", "-b", "freshness-worktree", worktree);
        using var snapshots = new SnapshotService(workspace.Config);
        await snapshots.RefreshAsync();
        Assert.True(File.Exists(Path.Combine(worktree, ".git")));

        File.WriteAllText(Path.Combine(worktree, "tracked.txt"), "changed");
        await EventuallyAsync(() => Repo(snapshots.Current, "Worktree")?.DirtyCount == 1);
    }

    [Fact]
    public async Task ExternalWorktreeGitMetadataChange_IsVisibleWithinTenSeconds()
    {
        using var workspace = new FreshnessWorkspace();
        var source = workspace.CreateSourceRepository("source");
        TestGit.Run(source, "remote", "add", "origin", "https://example.test/team/Worktree_Impl.git");
        var worktree = Path.Combine(workspace.Root, "Worktree_Impl");
        TestGit.Run(source, "worktree", "add", "-b", "freshness-worktree", worktree);
        var git = new ObservedGit();
        using var snapshots = new SnapshotService(workspace.Config, new LocalScanner(git));
        await snapshots.RefreshAsync();
        git.Clear();

        TestGit.Run(worktree, "checkout", "-b", "external-switch");
        await EventuallyAsync(() => Repo(snapshots.Current, "Worktree")?.Branch == "external-switch", 10000);

        Assert.All(git.StatusPaths, path => Assert.True(SamePath(path, worktree)));
    }

    [Fact]
    public async Task ExternalWorktreeUpstreamRefChange_IsVisibleWithinTenSeconds()
    {
        using var workspace = new FreshnessWorkspace();
        var source = workspace.CreateSourceRepository("source");
        TestGit.Run(source, "remote", "add", "origin", "https://example.test/team/Shared_Impl.git");
        var worktree = Path.Combine(workspace.Root, "Shared_Impl");
        TestGit.Run(source, "worktree", "add", "-b", "freshness-shared", worktree);
        TestGit.Run(source, "update-ref", "refs/remotes/origin/freshness-shared", "HEAD");
        TestGit.Run(worktree, "branch", "--set-upstream-to=origin/freshness-shared", "freshness-shared");
        File.WriteAllText(Path.Combine(source, "tracked.txt"), "new commit outside the workspace");
        TestGit.CommitAll(source, "source advances");
        var git = new ObservedGit();
        var factory = new FakeWatcherFactory();
        using var snapshots = new SnapshotService(workspace.Config, new LocalScanner(git), factory.Create);
        var baseline = await snapshots.RefreshAsync();
        Assert.Equal(0, Repo(baseline, "Shared")?.Behind);
        git.Clear();

        TestGit.Run(source, "update-ref", "refs/remotes/origin/freshness-shared", "HEAD");
        await EventuallyAsync(() => Repo(snapshots.Current, "Shared")?.Behind == 1, 10000);

        Assert.All(git.StatusPaths, path => Assert.True(SamePath(path, worktree)));
    }

    [Fact]
    public async Task ExternalWorktreeLocalUpstreamChange_IsVisibleWithinTenSeconds()
    {
        using var workspace = new FreshnessWorkspace();
        var source = workspace.CreateSourceRepository("source");
        TestGit.Run(source, "remote", "add", "origin", "https://example.test/team/LocalUpstream_Impl.git");
        TestGit.Run(source, "branch", "-m", "nested/source");
        var worktree = Path.Combine(workspace.Root, "LocalUpstream_Impl");
        TestGit.Run(source, "worktree", "add", "-b", "local-tracking", worktree);
        TestGit.Run(worktree, "branch", "--set-upstream-to=nested/source", "local-tracking");
        var git = new ObservedGit();
        var factory = new FakeWatcherFactory();
        using var snapshots = new SnapshotService(workspace.Config, new LocalScanner(git), factory.Create);
        var baseline = await snapshots.RefreshAsync();
        Assert.Equal(0, Repo(baseline, "LocalUpstream")?.Behind);
        git.Clear();

        File.WriteAllText(Path.Combine(source, "tracked.txt"), "new local upstream commit");
        TestGit.CommitAll(source, "local upstream advances");
        await EventuallyAsync(() => Repo(snapshots.Current, "LocalUpstream")?.Behind == 1, 10000);

        Assert.All(git.StatusPaths, path => Assert.True(SamePath(path, worktree)));
    }

    [Fact]
    public async Task ExternalWorktreeSymbolicUpstreamTargetChange_IsVisibleWithinTenSeconds()
    {
        using var workspace = new FreshnessWorkspace();
        var source = workspace.CreateSourceRepository("source");
        TestGit.Run(source, "remote", "add", "origin", "https://example.test/team/Symbolic_Impl.git");
        var worktree = Path.Combine(workspace.Root, "Symbolic_Impl");
        TestGit.Run(source, "worktree", "add", "-b", "symbolic-worktree", worktree);
        TestGit.Run(source, "update-ref", "refs/remotes/origin/trunk", "HEAD");
        TestGit.Run(source, "update-ref", "refs/remotes/origin/other", "HEAD");
        TestGit.Run(source, "symbolic-ref", "refs/remotes/origin/HEAD", "refs/remotes/origin/alias");
        TestGit.Run(source, "symbolic-ref", "refs/remotes/origin/alias", "refs/remotes/origin/trunk");
        TestGit.Run(worktree, "config", "branch.symbolic-worktree.remote", "origin");
        TestGit.Run(worktree, "config", "branch.symbolic-worktree.merge", "refs/heads/HEAD");
        File.WriteAllText(Path.Combine(source, "tracked.txt"), "advance symbolic upstream");
        TestGit.CommitAll(source, "advance source");
        var factory = new FakeWatcherFactory();
        using var snapshots = new SnapshotService(workspace.Config, null, factory.Create);
        var baseline = await snapshots.RefreshAsync();
        Assert.Equal(0, Repo(baseline, "Symbolic")?.Behind);

        TestGit.Run(source, "update-ref", "refs/remotes/origin/trunk", "HEAD");
        await EventuallyAsync(() => Repo(snapshots.Current, "Symbolic")?.Behind == 1, 10000);
        TestGit.Run(source, "symbolic-ref", "refs/remotes/origin/alias", "refs/remotes/origin/other");
        await EventuallyAsync(() => Repo(snapshots.Current, "Symbolic")?.Behind == 0, 10000);
        TestGit.Run(source, "update-ref", "refs/remotes/origin/other", "HEAD");
        await EventuallyAsync(() => Repo(snapshots.Current, "Symbolic")?.Behind == 1, 10000);
    }

    [Fact]
    public async Task ExternalWorktreeSymbolicHeadTargetChange_IsVisibleWithinTenSeconds()
    {
        using var workspace = new FreshnessWorkspace();
        var source = workspace.CreateSourceRepository("source");
        TestGit.Run(source, "remote", "add", "origin", "https://example.test/team/SymbolicHead_Impl.git");
        var worktree = Path.Combine(workspace.Root, "SymbolicHead_Impl");
        TestGit.Run(source, "worktree", "add", "-b", "symbolic/worktree", worktree);
        TestGit.Run(source, "branch", "actual/first");
        TestGit.Run(source, "branch", "actual/second");
        TestGit.Run(source, "symbolic-ref", "refs/heads/symbolic/worktree", "refs/heads/actual/first");
        File.WriteAllText(Path.Combine(source, "tracked.txt"), "advance symbolic head target");
        TestGit.CommitAll(source, "advance source");
        var factory = new FakeWatcherFactory();
        using var snapshots = new SnapshotService(workspace.Config, null, factory.Create);
        var baseline = await snapshots.RefreshAsync();
        Assert.Equal("actual/first", Repo(baseline, "SymbolicHead")?.Branch);
        Assert.Equal(0, Repo(baseline, "SymbolicHead")?.DirtyCount);

        TestGit.Run(source, "update-ref", "refs/heads/actual/first", "HEAD");
        await EventuallyAsync(() => Repo(snapshots.Current, "SymbolicHead")?.DirtyCount == 1, 10000);
        TestGit.Run(source, "symbolic-ref", "refs/heads/symbolic/worktree", "refs/heads/actual/second");
        await EventuallyAsync(() =>
            Repo(snapshots.Current, "SymbolicHead") is { Branch: "actual/second", DirtyCount: 0 }, 10000);
        TestGit.Run(source, "update-ref", "refs/heads/actual/second", "HEAD");
        await EventuallyAsync(() => Repo(snapshots.Current, "SymbolicHead")?.DirtyCount == 1, 10000);
    }

    [Fact]
    public async Task ExplicitWorktreeVerification_PublishesChangedIndex()
    {
        using var workspace = new FreshnessWorkspace();
        var source = workspace.CreateSourceRepository("source");
        TestGit.Run(source, "remote", "add", "origin", "https://example.test/team/Verify_Impl.git");
        var worktree = Path.Combine(workspace.Root, "Verify_Impl");
        TestGit.Run(source, "worktree", "add", "-b", "verify", worktree);
        TestGit.Run(source, "update-ref", "refs/remotes/origin/verify", "HEAD");
        TestGit.Run(worktree, "branch", "--set-upstream-to=origin/verify", "verify");
        var factory = new FakeWatcherFactory();
        using var snapshots = new SnapshotService(workspace.Config, null, factory.Create);
        await snapshots.RefreshAsync();
        File.WriteAllText(Path.Combine(worktree, "tracked.txt"), "staged change");
        TestGit.Run(worktree, "add", "tracked.txt");
        var method = typeof(SnapshotService).GetMethod("RefreshLocalAsync",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;

        await (Task)method.Invoke(snapshots, new object[]
        {
            new LocalRefreshBatch(Array.Empty<string>(), false, true, false, false, false), CancellationToken.None
        })!;

        Assert.Equal(1, Repo(snapshots.Current, "Verify")?.StagedCount);
    }

    [Fact]
    public async Task ExternalPrivateWorktreeUpstreamTargetUpdate_IsVisibleWithinTenSeconds()
    {
        using var workspace = new FreshnessWorkspace();
        var source = workspace.CreateSourceRepository("source");
        TestGit.Run(source, "remote", "add", "origin", "https://example.test/team/PrivateUpstream_Impl.git");
        var worktree = Path.Combine(workspace.Root, "PrivateUpstream_Impl");
        TestGit.Run(source, "worktree", "add", "-b", "private-upstream", worktree);
        TestGit.Run(worktree, "update-ref", "refs/worktree/target", "HEAD");
        TestGit.Run(source, "symbolic-ref", "refs/remotes/origin/HEAD", "refs/worktree/target");
        TestGit.Run(worktree, "config", "branch.private-upstream.remote", "origin");
        TestGit.Run(worktree, "config", "branch.private-upstream.merge", "refs/heads/HEAD");
        File.WriteAllText(Path.Combine(source, "tracked.txt"), "advance private upstream ref");
        TestGit.CommitAll(source, "advance source");
        var newHead = TestGit.Capture(source, "rev-parse", "HEAD");
        var factory = new FakeWatcherFactory();
        using var snapshots = new SnapshotService(workspace.Config, null, factory.Create);
        var baseline = await snapshots.RefreshAsync();
        Assert.Equal(0, Repo(baseline, "PrivateUpstream")?.Behind);

        TestGit.Run(worktree, "update-ref", "refs/worktree/target", newHead);
        await EventuallyAsync(() => Repo(snapshots.Current, "PrivateUpstream")?.Behind == 1, 10000);
    }

    [Fact]
    public async Task ExternalReftableWorktreeUpstreamChange_IsVisibleWithinTenSeconds()
    {
        using var workspace = new FreshnessWorkspace();
        var source = Path.GetFullPath(Path.Combine(workspace.Root, "..", "reftable-source"));
        Directory.CreateDirectory(source);
        try { TestGit.Run(source, "init", "-q", "--ref-format=reftable"); }
        catch (InvalidOperationException ex) when (ex.Message.Contains("unknown option", StringComparison.OrdinalIgnoreCase))
        {
            throw Xunit.Sdk.SkipException.ForSkip("This Git version does not support reftable repositories.");
        }
        TestGit.ConfigureIdentity(source);
        File.WriteAllText(Path.Combine(source, "tracked.txt"), "initial");
        TestGit.CommitAll(source, "initial");
        TestGit.Run(source, "remote", "add", "origin", "https://example.test/team/Reftable_Impl.git");
        var worktree = Path.Combine(workspace.Root, "Reftable_Impl");
        TestGit.Run(source, "worktree", "add", "-b", "reftable-worktree", worktree);
        TestGit.Run(source, "update-ref", "refs/remotes/origin/reftable-worktree", "HEAD");
        TestGit.Run(worktree, "branch", "--set-upstream-to=origin/reftable-worktree", "reftable-worktree");
        File.WriteAllText(Path.Combine(source, "tracked.txt"), "advance reftable upstream");
        TestGit.CommitAll(source, "advance source");
        var factory = new FakeWatcherFactory();
        using var snapshots = new SnapshotService(workspace.Config, null, factory.Create);
        var baseline = await snapshots.RefreshAsync();
        Assert.Equal(0, Repo(baseline, "Reftable")?.Behind);

        TestGit.Run(source, "update-ref", "refs/remotes/origin/reftable-worktree", "HEAD");
        await EventuallyAsync(() => Repo(snapshots.Current, "Reftable")?.Behind == 1, 10000);
    }

    [Fact]
    public async Task ExternalWorktreeNestedTagChange_IsVisibleWithinTenSeconds()
    {
        using var workspace = new FreshnessWorkspace();
        var source = workspace.CreateSourceRepository("source");
        TestGit.Run(source, "remote", "add", "origin", "https://example.test/team/NestedTags_Impl.git");
        var worktree = Path.Combine(workspace.Root, "NestedTags_Impl");
        TestGit.Run(source, "worktree", "add", "-b", "tag-worktree", worktree);
        TestGit.Run(worktree, "checkout", "--detach", "-q");
        TestGit.Run(source, "tag", "suite/old");
        var git = new ObservedGit();
        var factory = new FakeWatcherFactory();
        using var snapshots = new SnapshotService(workspace.Config, new LocalScanner(git), factory.Create);
        var baseline = await snapshots.RefreshAsync();
        Assert.Equal("suite/old", Repo(baseline, "NestedTags")?.Tag);
        git.Clear();

        TestGit.Run(source, "tag", "suite/new");
        await EventuallyAsync(() => Repo(snapshots.Current, "NestedTags")?.Tag is null
            && git.StatusPaths.Count > 0, 10000);

        Assert.All(git.StatusPaths, path => Assert.True(SamePath(path, worktree)));
    }

    [Fact]
    public async Task ExternalWorktreeIndexLock_IsVisibleWithinTenSeconds()
    {
        using var workspace = new FreshnessWorkspace();
        var source = workspace.CreateSourceRepository("source");
        TestGit.Run(source, "remote", "add", "origin", "https://example.test/team/BusyWorktree_Impl.git");
        var worktree = Path.Combine(workspace.Root, "BusyWorktree_Impl");
        TestGit.Run(source, "worktree", "add", "-b", "busy-worktree", worktree);
        var git = new ObservedGit();
        var factory = new FakeWatcherFactory();
        using var snapshots = new SnapshotService(workspace.Config, new LocalScanner(git), factory.Create);
        var baseline = await snapshots.RefreshAsync();
        Assert.DoesNotContain("busy", Repo(baseline, "BusyWorktree")!.Flags);
        git.Clear();

        var gitDirectory = LocalScanner.ResolveGitDirectory(worktree)!;
        File.WriteAllText(Path.Combine(gitDirectory, "index.lock"), "external git lock");
        await EventuallyAsync(() => Repo(snapshots.Current, "BusyWorktree")?.Flags.Contains("busy") == true, 10000);

        Assert.All(git.StatusPaths, path => Assert.True(SamePath(path, worktree)));
    }

    [Fact]
    public async Task ExternalWorktreeRefChangeDuringScan_IsNotLostToTheNewBaseline()
    {
        using var workspace = new FreshnessWorkspace();
        var source = workspace.CreateSourceRepository("source");
        TestGit.Run(source, "remote", "add", "origin", "https://example.test/team/RaceWorktree_Impl.git");
        var worktree = Path.Combine(workspace.Root, "RaceWorktree_Impl");
        TestGit.Run(source, "worktree", "add", "-b", "freshness-race", worktree);
        TestGit.Run(source, "update-ref", "refs/remotes/origin/freshness-race", "HEAD");
        TestGit.Run(worktree, "branch", "--set-upstream-to=origin/freshness-race", "freshness-race");
        File.WriteAllText(Path.Combine(source, "tracked.txt"), "new commit outside the workspace");
        TestGit.CommitAll(source, "source advances");
        var git = new ObservedGit();
        var factory = new FakeWatcherFactory();
        using var snapshots = new SnapshotService(workspace.Config, new LocalScanner(git), factory.Create);
        var baseline = await snapshots.RefreshAsync();
        Assert.Equal(0, Repo(baseline, "RaceWorktree")?.Behind);
        git.BlockNextStatus();

        var refresh = snapshots.RefreshAsync();
        await git.StatusBlocked.Task.WaitAsync(TimeSpan.FromSeconds(10));
        TestGit.Run(source, "update-ref", "refs/remotes/origin/freshness-race", "HEAD");
        git.ReleaseStatus();
        await refresh;
        await EventuallyAsync(() => Repo(snapshots.Current, "RaceWorktree")?.Behind == 1, 10000);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task FullWorktreeScan_ChangedMetadataIsStaleUntilStableRetry(bool firstScan)
    {
        using var workspace = new FreshnessWorkspace();
        var source = workspace.CreateSourceRepository("source");
        TestGit.Run(source, "remote", "add", "origin", "https://example.test/team/UnstableFull_Impl.git");
        var worktree = Path.Combine(workspace.Root, "UnstableFull_Impl");
        TestGit.Run(source, "worktree", "add", "-b", "unstable-full", worktree);
        TestGit.Run(source, "update-ref", "refs/remotes/origin/unstable-full", "HEAD");
        TestGit.Run(worktree, "branch", "--set-upstream-to=origin/unstable-full", "unstable-full");
        File.WriteAllText(Path.Combine(source, "tracked.txt"), "new upstream commit");
        TestGit.CommitAll(source, "advance source");
        workspace.CreateRepository("StableFull_Impl");
        var git = new ObservedGit();
        var factory = new FakeWatcherFactory();
        var clock = new AdjustableTimeProvider();
        using var snapshots = new SnapshotService(workspace.Config, new LocalScanner(git), factory.Create, clock);
        var previous = firstScan ? null : await snapshots.RefreshAsync();
        File.WriteAllText(Path.Combine(worktree, "tracked.txt"), "local edit");
        git.BlockNextStatus(worktree);

        var refresh = snapshots.RefreshAsync();
        try
        {
            await git.StatusBlocked.Task.WaitAsync(TimeSpan.FromSeconds(10));
            TestGit.Run(source, "update-ref", "refs/remotes/origin/unstable-full", "HEAD");
        }
        finally
        {
            git.ReleaseStatus();
        }

        var inconsistent = await refresh;
        Assert.True(inconsistent.Freshness!.LocalStale);
        Assert.True(Repo(inconsistent, "UnstableFull")!.IsStale);
        Assert.Equal("UNKNOWN", Repo(inconsistent, "UnstableFull")!.State);
        Assert.Null(Repo(inconsistent, "UnstableFull")!.ErrorCode);
        Assert.Equal(previous?.Freshness?.LocalScanAt, inconsistent.Freshness.LocalScanAt);
        Assert.False(Repo(inconsistent, "StableFull")!.IsStale);
        if (previous is not null) Assert.Equal(0, Repo(inconsistent, "UnstableFull")!.DirtyCount);

        clock.Advance(TimeSpan.FromSeconds(6));
        await EventuallyAsync(() => snapshots.Current?.Freshness?.LocalStale == false
            && Repo(snapshots.Current, "UnstableFull")?.Behind == 1
            && Repo(snapshots.Current, "UnstableFull")?.DirtyCount == 1
            && Repo(snapshots.Current, "UnstableFull")?.IsStale == false, 10000);
    }

    [Fact]
    public async Task IncrementalWorktreeScan_ChangedMetadataIsStaleUntilStableRetry()
    {
        using var workspace = new FreshnessWorkspace();
        var source = workspace.CreateSourceRepository("source");
        TestGit.Run(source, "remote", "add", "origin", "https://example.test/team/UnstableIncremental_Impl.git");
        var worktree = Path.Combine(workspace.Root, "UnstableIncremental_Impl");
        TestGit.Run(source, "worktree", "add", "-b", "unstable-incremental", worktree);
        TestGit.Run(source, "update-ref", "refs/remotes/origin/unstable-incremental", "HEAD");
        TestGit.Run(worktree, "branch", "--set-upstream-to=origin/unstable-incremental", "unstable-incremental");
        File.WriteAllText(Path.Combine(source, "tracked.txt"), "new upstream commit");
        TestGit.CommitAll(source, "advance source");
        var stable = workspace.CreateRepository("StableIncremental_Impl");
        var git = new ObservedGit();
        var factory = new FakeWatcherFactory();
        var clock = new AdjustableTimeProvider();
        using var snapshots = new SnapshotService(workspace.Config, new LocalScanner(git), factory.Create, clock);
        var previous = await snapshots.RefreshAsync();
        var published = new TaskCompletionSource<SnapshotDto>(TaskCreationOptions.RunContinuationsAsynchronously);
        snapshots.SnapshotPublished += snapshot => published.TrySetResult(snapshot);
        File.WriteAllText(Path.Combine(worktree, "tracked.txt"), "local edit");
        git.BlockNextStatus(worktree);

        factory.Latest!.Emit(Path.Combine(worktree, "tracked.txt"));
        try
        {
            await git.StatusBlocked.Task.WaitAsync(TimeSpan.FromSeconds(10));
            TestGit.Run(source, "update-ref", "refs/remotes/origin/unstable-incremental", "HEAD");
        }
        finally
        {
            git.ReleaseStatus();
        }

        var inconsistent = await published.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.True(inconsistent.Freshness!.LocalStale);
        Assert.True(Repo(inconsistent, "UnstableIncremental")!.IsStale);
        Assert.Equal("UNKNOWN", Repo(inconsistent, "UnstableIncremental")!.State);
        Assert.Null(Repo(inconsistent, "UnstableIncremental")!.ErrorCode);
        Assert.Equal(previous.Freshness!.LocalScanAt, inconsistent.Freshness.LocalScanAt);
        Assert.False(Repo(inconsistent, "StableIncremental")!.IsStale);
        Assert.Equal(0, Repo(inconsistent, "UnstableIncremental")!.DirtyCount);

        File.WriteAllText(Path.Combine(stable, "tracked.txt"), "unrelated edit");
        factory.Latest!.Emit(Path.Combine(stable, "tracked.txt"));
        await EventuallyAsync(() => Repo(snapshots.Current, "StableIncremental")?.DirtyCount == 1, 10000);
        Assert.True(snapshots.Current!.Freshness!.LocalStale);
        Assert.True(Repo(snapshots.Current, "UnstableIncremental")!.IsStale);

        clock.Advance(TimeSpan.FromSeconds(6));
        await EventuallyAsync(() => snapshots.Current?.Freshness?.LocalStale == false
            && Repo(snapshots.Current, "UnstableIncremental")?.Behind == 1
            && Repo(snapshots.Current, "UnstableIncremental")?.DirtyCount == 1
            && Repo(snapshots.Current, "UnstableIncremental")?.IsStale == false, 10000);
    }

    [Fact]
    public async Task FullVerification_WithAnInconsistentWorktreeDoesNotRenewTheThirtySecondDeadline()
    {
        using var workspace = new FreshnessWorkspace();
        var source = workspace.CreateSourceRepository("source");
        TestGit.Run(source, "remote", "add", "origin", "https://example.test/team/UnstableDeadline_Impl.git");
        var worktree = Path.Combine(workspace.Root, "UnstableDeadline_Impl");
        TestGit.Run(source, "worktree", "add", "-b", "unstable-deadline", worktree);
        TestGit.Run(source, "update-ref", "refs/remotes/origin/unstable-deadline", "HEAD");
        TestGit.Run(worktree, "branch", "--set-upstream-to=origin/unstable-deadline", "unstable-deadline");
        File.WriteAllText(Path.Combine(source, "tracked.txt"), "new upstream commit");
        TestGit.CommitAll(source, "advance source");
        workspace.CreateRepository("StableDeadline_Impl");
        var git = new ObservedGit();
        var factory = new FakeWatcherFactory();
        var clock = new AdjustableTimeProvider();
        using var snapshots = new SnapshotService(workspace.Config, new LocalScanner(git), factory.Create, clock);
        var previous = await snapshots.RefreshAsync();
        git.BlockNextStatus(worktree);
        var method = typeof(SnapshotService).GetMethod("RefreshLocalAsync",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
        var verification = (Task)method.Invoke(snapshots, new object[]
        {
            new LocalRefreshBatch(new[] { worktree }, false, true, false, false, false), CancellationToken.None
        })!;
        var published = new TaskCompletionSource<SnapshotDto>(TaskCreationOptions.RunContinuationsAsynchronously);

        try
        {
            await git.StatusBlocked.Task.WaitAsync(TimeSpan.FromSeconds(10));
            clock.Advance(TimeSpan.FromSeconds(30));
            Assert.True(snapshots.Current!.Freshness!.LocalStale);
            snapshots.SnapshotPublished += snapshot => published.TrySetResult(snapshot);
            TestGit.Run(source, "update-ref", "refs/remotes/origin/unstable-deadline", "HEAD");
        }
        finally
        {
            git.ReleaseStatus();
        }

        await verification;
        var inconsistent = await published.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.True(inconsistent.Freshness!.LocalStale);
        Assert.True(Repo(inconsistent, "UnstableDeadline")!.IsStale);
        Assert.True(Repo(inconsistent, "StableDeadline")!.IsStale);
        Assert.Equal(previous.Freshness!.LocalScanAt, inconsistent.Freshness.LocalScanAt);
        await EventuallyAsync(() => snapshots.Current?.Freshness?.LocalStale == false
            && Repo(snapshots.Current, "UnstableDeadline")?.Behind == 1, 10000);
    }

    [Fact]
    public async Task PartialFullScan_AlsoMarksAnInconsistentWorktreeStale()
    {
        using var workspace = new FreshnessWorkspace();
        var source = workspace.CreateSourceRepository("source");
        TestGit.Run(source, "remote", "add", "origin", "https://example.test/team/UnstablePartial_Impl.git");
        var worktree = Path.Combine(workspace.Root, "UnstablePartial_Impl");
        TestGit.Run(source, "worktree", "add", "-b", "unstable-partial", worktree);
        TestGit.Run(source, "update-ref", "refs/remotes/origin/unstable-partial", "HEAD");
        TestGit.Run(worktree, "branch", "--set-upstream-to=origin/unstable-partial", "unstable-partial");
        File.WriteAllText(Path.Combine(source, "tracked.txt"), "new upstream commit");
        TestGit.CommitAll(source, "advance source");
        var failed = workspace.CreateRepository("FailedPartial_Impl");
        workspace.CreateRepository("StablePartial_Impl");
        var git = new ObservedGit();
        var factory = new FakeWatcherFactory();
        var clock = new AdjustableTimeProvider();
        using var snapshots = new SnapshotService(workspace.Config, new LocalScanner(git), factory.Create, clock);
        var previous = await snapshots.RefreshAsync();
        File.WriteAllText(Path.Combine(worktree, "tracked.txt"), "local edit");
        git.FailStatus = true;
        git.FailStatusPath = failed;
        git.BlockNextStatus(worktree);

        var refresh = snapshots.RefreshAsync();
        try
        {
            await git.StatusBlocked.Task.WaitAsync(TimeSpan.FromSeconds(10));
            TestGit.Run(source, "update-ref", "refs/remotes/origin/unstable-partial", "HEAD");
        }
        finally
        {
            git.ReleaseStatus();
        }

        var inconsistent = await refresh;
        Assert.True(inconsistent.Freshness!.LocalStale);
        Assert.True(Repo(inconsistent, "UnstablePartial")!.IsStale);
        Assert.Equal(0, Repo(inconsistent, "UnstablePartial")!.DirtyCount);
        Assert.Null(Repo(inconsistent, "UnstablePartial")!.ErrorCode);
        Assert.True(Repo(inconsistent, "FailedPartial")!.IsStale);
        Assert.Equal("E_SCAN_FAILED", Repo(inconsistent, "FailedPartial")!.ErrorCode);
        Assert.False(Repo(inconsistent, "StablePartial")!.IsStale);
        Assert.Equal(previous.Freshness!.LocalScanAt, inconsistent.Freshness.LocalScanAt);

        git.FailStatus = false;
        clock.Advance(TimeSpan.FromSeconds(6));
        factory.Latest!.Emit(Path.Combine(failed, "tracked.txt"));
        await EventuallyAsync(() => snapshots.Current?.Freshness?.LocalStale == false
            && Repo(snapshots.Current, "UnstablePartial")?.Behind == 1
            && Repo(snapshots.Current, "UnstablePartial")?.DirtyCount == 1
            && Repo(snapshots.Current, "FailedPartial")?.IsStale == false, 10000);
    }

    [Theory]
    [InlineData("getRepoTree")]
    [InlineData("getWorkspaceTree")]
    public async Task IncrementalSnapshot_RefreshesFileTreeGitAnnotations(string method)
    {
        using var workspace = new FreshnessWorkspace();
        var repository = workspace.CreateRepository("TreeCache_Impl");
        var config = workspace.RouterConfig();
        var factory = new FakeWatcherFactory();
        using var snapshots = new SnapshotService(config, null, factory.Create);
        var previous = await snapshots.RefreshAsync();
        using var router = new HostCommandRouter(config, snapshots);
        await router.StartupRetention;
        var parameters = method == "getRepoTree"
            ? JsonSerializer.SerializeToElement(new { componentId = "TreeCache", repoType = "IMPL", path = "" })
            : JsonSerializer.SerializeToElement(new { path = "TreeCache_Impl" });

        async Task<(string? Tracked, string? NewFile)> ReadAnnotationsAsync()
        {
            var result = await router.DispatchAsync(method, parameters, CancellationToken.None);
            Assert.True(result.Ok, result.Error?.Message);
            return result.Data switch
            {
                RepoTreeDto tree => (
                    tree.Entries.Single(entry => entry.Name == "tracked.txt").GitStatus,
                    tree.Entries.SingleOrDefault(entry => entry.Name == "new.txt")?.GitStatus),
                WorkspaceTreeDto tree => (
                    tree.Entries.Single(entry => entry.Name == "tracked.txt").GitStatus,
                    tree.Entries.SingleOrDefault(entry => entry.Name == "new.txt")?.GitStatus),
                _ => throw new InvalidOperationException("Unexpected file tree result")
            };
        }

        var initial = await ReadAnnotationsAsync();
        Assert.Equal("NONE", initial.Tracked);
        Assert.Null(initial.NewFile);
        File.WriteAllText(Path.Combine(repository, "tracked.txt"), "changed");
        File.WriteAllText(Path.Combine(repository, "new.txt"), "new");
        factory.Latest!.Emit(Path.Combine(repository, "tracked.txt"));
        await EventuallyAsync(() => snapshots.Current?.GeneratedAt != previous.GeneratedAt
            && Repo(snapshots.Current, "TreeCache")?.DirtyCount == 1
            && Repo(snapshots.Current, "TreeCache")?.UntrackedCount == 1, 10000);

        var updated = await ReadAnnotationsAsync();
        Assert.Equal("MODIFIED", updated.Tracked);
        Assert.Equal("UNTRACKED", updated.NewFile);
    }

    [Theory]
    [InlineData("getRepoTree")]
    [InlineData("getWorkspaceTree")]
    [InlineData("openPath")]
    public async Task IncrementalSnapshot_RefreshesSubmoduleRestrictions(string method)
    {
        using var workspace = new FreshnessWorkspace();
        var repository = workspace.CreateRepository("SubmoduleCache_Impl");
        var config = workspace.RouterConfig();
        var factory = new FakeWatcherFactory();
        using var snapshots = new SnapshotService(config, null, factory.Create);
        var previous = await snapshots.RefreshAsync();
        var launcher = new RecordingLauncher();
        using var router = new HostCommandRouter(config, snapshots, launcher);
        await router.StartupRetention;
        var rootParameters = JsonSerializer.SerializeToElement(
            new { componentId = "SubmoduleCache", repoType = "IMPL", path = "" });
        Assert.True((await router.DispatchAsync("getRepoTree", rootParameters, CancellationToken.None)).Ok);

        var nested = Path.Combine(repository, "nested");
        Directory.CreateDirectory(nested);
        File.WriteAllText(Path.Combine(nested, "inside.txt"), "not managed");
        File.WriteAllText(Path.Combine(repository, ".gitmodules"),
            "[submodule \"nested\"]\n\tpath = nested\n\turl = https://example.test/unused.git\n");
        factory.Latest!.Emit(Path.Combine(repository, ".gitmodules"));
        await EventuallyAsync(() => snapshots.Current?.GeneratedAt != previous.GeneratedAt
            && Repo(snapshots.Current, "SubmoduleCache")?.UntrackedCount > 0, 10000);

        var parameters = method switch
        {
            "getRepoTree" => JsonSerializer.SerializeToElement(
                new { componentId = "SubmoduleCache", repoType = "IMPL", path = "nested" }),
            "getWorkspaceTree" => JsonSerializer.SerializeToElement(new { path = "SubmoduleCache_Impl/nested" }),
            _ => JsonSerializer.SerializeToElement(
                new { componentId = "SubmoduleCache", repoType = "IMPL", path = "nested/inside.txt" })
        };
        var result = await router.DispatchAsync(method, parameters, CancellationToken.None);
        Assert.False(result.Ok);
        Assert.Equal(BridgeErrorCodes.Submodule, result.Error!.Code);
        Assert.Empty(launcher.Calls);
    }

    [Theory]
    [InlineData("getRepoTree", true, false)]
    [InlineData("getWorkspaceTree", true, false)]
    [InlineData("getRepoTree", true, true)]
    [InlineData("getRepoTree", false, true)]
    public async Task InFlightTreeRead_DoesNotReturnOrRetainAnnotationsFromAnOldGeneration(
        string method, bool publishSnapshot, bool invalidateManually)
    {
        using var workspace = new FreshnessWorkspace();
        var repository = workspace.CreateRepository("TreeRace_Impl");
        var config = workspace.RouterConfig();
        var factory = new FakeWatcherFactory();
        using var snapshots = new SnapshotService(config, null, factory.Create);
        var previous = await snapshots.RefreshAsync();
        var git = new ObservedGit();
        using var router = new HostCommandRouter(config, snapshots, null, null, null, null, git);
        await router.StartupRetention;
        var parameters = method == "getRepoTree"
            ? JsonSerializer.SerializeToElement(new { componentId = "TreeRace", repoType = "IMPL", path = "" })
            : JsonSerializer.SerializeToElement(new { path = "TreeRace_Impl" });
        git.BlockNextStatus();
        var oldRead = router.DispatchAsync(method, parameters, CancellationToken.None);
        try
        {
            await git.StatusBlocked.Task.WaitAsync(TimeSpan.FromSeconds(10));
            File.WriteAllText(Path.Combine(repository, "tracked.txt"), "changed");
            if (publishSnapshot)
            {
                factory.Latest!.Emit(Path.Combine(repository, "tracked.txt"));
                await EventuallyAsync(() => Repo(snapshots.Current, "TreeRace")?.DirtyCount == 1, 10000);
            }
            else
            {
                Assert.Same(previous, snapshots.Current);
            }
            if (invalidateManually) router.InvalidateCaches();
        }
        finally
        {
            git.ReleaseStatus();
        }

        var old = await oldRead;
        Assert.True(old.Ok, old.Error?.Message);
        var updated = await router.DispatchAsync(method, parameters, CancellationToken.None);
        Assert.True(updated.Ok, updated.Error?.Message);
        static string? TrackedStatus(CommandResult result) => result.Data switch
        {
            RepoTreeDto tree => tree.Entries.Single(entry => entry.Name == "tracked.txt").GitStatus,
            WorkspaceTreeDto tree => tree.Entries.Single(entry => entry.Name == "tracked.txt").GitStatus,
            _ => throw new InvalidOperationException("Unexpected file tree result")
        };
        Assert.Equal("MODIFIED", TrackedStatus(updated));
        Assert.Equal("MODIFIED", TrackedStatus(old));
    }

    [Fact]
    public async Task RepeatedTreeInvalidation_StopsRetryingWhenRequestIsCanceled()
    {
        using var workspace = new FreshnessWorkspace();
        workspace.CreateRepository("TreeCancel_Impl");
        var config = workspace.RouterConfig();
        var factory = new FakeWatcherFactory();
        using var snapshots = new SnapshotService(config, null, factory.Create);
        await snapshots.RefreshAsync();
        var git = new InvalidateOnStatusGit();
        using var router = new HostCommandRouter(config, snapshots, null, null, null, null, git);
        await router.StartupRetention;
        using var cancellation = new CancellationTokenSource();
        var invalidations = 0;
        git.OnStatus = () =>
        {
            router.InvalidateCaches();
            if (Interlocked.Increment(ref invalidations) == 2) cancellation.Cancel();
        };
        var parameters = JsonSerializer.SerializeToElement(
            new { componentId = "TreeCancel", repoType = "IMPL", path = "" });

        var result = await router.DispatchAsync("getRepoTree", parameters, cancellation.Token)
            .WaitAsync(TimeSpan.FromSeconds(10));

        Assert.False(result.Ok);
        Assert.Equal(BridgeErrorCodes.Timeout, result.Error!.Code);
        Assert.Equal(2, invalidations);
    }

    [Fact]
    public async Task UnchangedDirectWorktree_IsNotRescannedOnThePeriodicMetadataCheck()
    {
        using var workspace = new FreshnessWorkspace();
        var source = workspace.CreateSourceRepository("source");
        TestGit.Run(source, "remote", "add", "origin", "https://example.test/team/QuietWorktree_Impl.git");
        var worktree = Path.Combine(workspace.Root, "QuietWorktree_Impl");
        TestGit.Run(source, "worktree", "add", "-b", "freshness-quiet", worktree);
        var git = new ObservedGit();
        var factory = new FakeWatcherFactory();
        using var snapshots = new SnapshotService(workspace.Config, new LocalScanner(git), factory.Create);
        await snapshots.RefreshAsync();
        git.Clear();

        await Task.Delay(TimeSpan.FromSeconds(7));

        Assert.Empty(git.StatusPaths);
    }

    [Fact]
    public async Task ExternalWorktreeRefChangeDuringFirstScan_IsNotLostToTheNewBaseline()
    {
        using var workspace = new FreshnessWorkspace();
        var source = workspace.CreateSourceRepository("source");
        TestGit.Run(source, "remote", "add", "origin", "https://example.test/team/FirstRace_Impl.git");
        var worktree = Path.Combine(workspace.Root, "FirstRace_Impl");
        TestGit.Run(source, "worktree", "add", "-b", "first-race", worktree);
        TestGit.Run(source, "update-ref", "refs/remotes/origin/first-race", "HEAD");
        TestGit.Run(worktree, "branch", "--set-upstream-to=origin/first-race", "first-race");
        File.WriteAllText(Path.Combine(source, "tracked.txt"), "new commit outside the workspace");
        TestGit.CommitAll(source, "source advances");
        var git = new ObservedGit();
        var factory = new FakeWatcherFactory();
        using var snapshots = new SnapshotService(workspace.Config, new LocalScanner(git), factory.Create);
        git.BlockNextStatus();

        var refresh = snapshots.RefreshAsync();
        await git.StatusBlocked.Task.WaitAsync(TimeSpan.FromSeconds(10));
        TestGit.Run(source, "update-ref", "refs/remotes/origin/first-race", "HEAD");
        git.ReleaseStatus();
        await refresh;
        await EventuallyAsync(() => Repo(snapshots.Current, "FirstRace")?.Behind == 1, 10000);
    }

    [Fact]
    public void Fingerprint_DetectsChangesToTheRefsRoot()
    {
        using var workspace = new FreshnessWorkspace();
        var repository = workspace.CreateFakeRepository("RefsRoot_Impl");
        var refs = Path.Combine(repository, ".git", "refs");
        Directory.CreateDirectory(refs);
        var target = LocalFingerprintTarget.Create(repository);
        var before = target.Read();

        Directory.SetLastWriteTimeUtc(refs, DateTime.UtcNow.AddSeconds(5));

        Assert.NotEqual(before, target.Read());
    }

    [Fact]
    public async Task FingerprintFallback_ScansOnlyTheRepositoryWithChangedMetadata()
    {
        using var workspace = new FreshnessWorkspace();
        var changed = workspace.CreateFakeRepository("FingerprintChanged_Impl");
        var unchanged = workspace.CreateFakeRepository("FingerprintUnchanged_Impl");
        var git = new ConcurrentStatusGit();
        var factory = new FakeWatcherFactory();
        using var snapshots = new SnapshotService(workspace.Config, new LocalScanner(git), factory.Create);
        await snapshots.RefreshAsync();
        git.ResetPeak();

        File.WriteAllText(Path.Combine(changed, "changed.txt"), "new");
        File.WriteAllText(Path.Combine(changed, ".git", "index"), "changed");
        await EventuallyAsync(() => Repo(snapshots.Current, "FingerprintChanged")?.UntrackedCount == 1, 18000);

        Assert.Contains(git.StatusPaths, path => SamePath(path, changed));
        Assert.DoesNotContain(git.StatusPaths, path => SamePath(path, unchanged));
    }

    [Fact]
    public async Task RepositoryRenameAndDeletion_UpdateOnlyTheAffectedDirectChild()
    {
        using var workspace = new FreshnessWorkspace();
        var oldPath = workspace.CreateFakeRepository("Before_Impl");
        var untouched = workspace.CreateFakeRepository("Untouched_Impl");
        var renamed = Path.Combine(workspace.Root, "After_Impl");
        var git = new ConcurrentStatusGit();
        var factory = new FakeWatcherFactory();
        using var snapshots = new SnapshotService(workspace.Config, new LocalScanner(git), factory.Create);
        await snapshots.RefreshAsync();
        git.ResetPeak();

        Directory.Move(oldPath, renamed);
        factory.Latest!.Emit(oldPath);
        factory.Latest.Emit(renamed);
        await EventuallyAsync(() => Repo(snapshots.Current, "Before") is null
            && Repo(snapshots.Current, "After") is not null);
        Assert.Contains(git.StatusPaths, path => SamePath(path, renamed));
        Assert.DoesNotContain(git.StatusPaths, path => SamePath(path, untouched));

        git.ResetPeak();
        Directory.Delete(renamed, recursive: true);
        factory.Latest.Emit(renamed);
        await EventuallyAsync(() => Repo(snapshots.Current, "After") is null);
        Assert.Empty(git.StatusPaths);
        Assert.NotNull(Repo(snapshots.Current, "Untouched"));
    }

    [Fact]
    public async Task Coordinator_DiscoversAtTenMinutesButNotEarlier()
    {
        using var workspace = new FreshnessWorkspace();
        var clock = new AdjustableTimeProvider();
        var factory = new FakeWatcherFactory();
        var batches = new ConcurrentQueue<LocalRefreshBatch>();
        using var coordinator = new LocalRefreshCoordinator(
            workspace.Root,
            _ => Array.Empty<string>(),
            (batch, _) =>
            {
                batches.Enqueue(batch);
                return Task.CompletedTask;
            },
            error => throw error,
            () => { },
            clock,
            factory.Create);
        coordinator.Start();
        await clock.Observed.Task.WaitAsync(TimeSpan.FromSeconds(5));

        clock.Advance(TimeSpan.FromMinutes(10) - TimeSpan.FromSeconds(1));
        await EventuallyAsync(() => batches.Any(batch => batch.VerifyAll), 4000);
        Assert.DoesNotContain(batches, batch => batch.Discover);

        clock.Advance(TimeSpan.FromSeconds(1));
        await EventuallyAsync(() => batches.Any(batch => batch.Discover), 4000);
    }

    [Fact]
    public async Task TenMinuteDiscovery_FindsADirectRepositoryWithoutAWatcherEvent()
    {
        using var workspace = new FreshnessWorkspace();
        workspace.CreateFakeRepository("Existing_Impl");
        var git = new ConcurrentStatusGit();
        var factory = new FakeWatcherFactory();
        var clock = new AdjustableTimeProvider();
        using var snapshots = new SnapshotService(workspace.Config, new LocalScanner(git), factory.Create, clock);
        await snapshots.RefreshAsync();
        var reads = clock.Reads;
        await EventuallyAsync(() => clock.Reads > reads, 4000);
        var added = workspace.CreateFakeRepository("Discovered_Impl");

        clock.Advance(TimeSpan.FromMinutes(10) - TimeSpan.FromSeconds(1));
        await Task.Delay(TimeSpan.FromSeconds(2));
        Assert.Null(Repo(snapshots.Current, "Discovered"));
        clock.Advance(TimeSpan.FromSeconds(1));
        await EventuallyAsync(() => Repo(snapshots.Current, "Discovered") is not null, 5000);
        Assert.Contains(git.StatusPaths, path => SamePath(path, added));
    }

    [Fact]
    public async Task DeepScan_PreservesPackedStashAndAnnotatedAndLightweightTags()
    {
        using var workspace = new FreshnessWorkspace();
        var repository = workspace.CreateRepository("PackedRefs_Impl");
        TestGit.Run(repository, "tag", "lightweight");
        TestGit.Run(repository, "tag", "-a", "annotated", "-m", "annotated tag");
        File.WriteAllText(Path.Combine(repository, "tracked.txt"), "stash me");
        TestGit.Run(repository, "stash", "push", "-q");
        TestGit.Run(repository, "checkout", "--detach", "-q");
        TestGit.Run(repository, "pack-refs", "--all", "--prune");

        var scan = await new LocalScanner().ScanAsync(workspace.Root, workspace.Config);
        var facts = Assert.Single(scan.Repos).Facts;

        Assert.True(scan.Succeeded);
        Assert.True(facts.Stashed);
        Assert.Equal(HeadKind.DetachedTag, facts.HeadKind);
        Assert.Equal(new[] { "annotated", "lightweight" }, facts.LocalTags.OrderBy(tag => tag));
        Assert.Equal(new[] { "annotated", "lightweight" }, facts.TagsAtHead.OrderBy(tag => tag));
    }

    [Fact]
    public async Task DeepScan_FindsPackedFallbackRemoteBranch()
    {
        using var workspace = new FreshnessWorkspace();
        var repository = workspace.CreateRepository("Fallback_Impl");
        var branch = TestGit.Capture(repository, "branch", "--show-current");
        TestGit.Run(repository, "update-ref", $"refs/remotes/origin/{branch}", "HEAD");
        TestGit.Run(repository, "pack-refs", "--all", "--prune");

        var scan = await new LocalScanner().ScanAsync(workspace.Root, workspace.Config);
        var facts = Assert.Single(scan.Repos).Facts;

        Assert.True(scan.Succeeded);
        Assert.True(facts.RemoteBranchExists);
        Assert.False(facts.UpstreamConfigured);
        Assert.Equal(0, facts.Ahead);
        Assert.Equal(0, facts.Behind);
    }

    [Fact]
    public async Task EventBurst_CoalescesWhilePublishingTheFinalState()
    {
        using var workspace = new FreshnessWorkspace();
        var repository = workspace.CreateRepository("Burst_Impl");
        var git = new ObservedGit();
        using var snapshots = new SnapshotService(workspace.Config, new LocalScanner(git));
        await snapshots.RefreshAsync();
        git.Clear();

        for (var index = 0; index < 30; index++)
        {
            File.WriteAllText(Path.Combine(repository, "tracked.txt"), $"edit {index}");
        }

        await EventuallyAsync(() => Repo(snapshots.Current, "Burst")?.DirtyCount == 1);
        await Task.Delay(750);
        Assert.InRange(git.StatusPaths.Count, 1, 2);
    }

    [Fact]
    public async Task FailedScan_RetainsLastGoodFactsAndMarksSnapshotStale()
    {
        using var workspace = new FreshnessWorkspace();
        var repository = workspace.CreateRepository("Failure_Impl");
        var git = new ObservedGit();
        using var snapshots = new SnapshotService(workspace.Config, new LocalScanner(git));
        var good = await snapshots.RefreshAsync();
        var head = Repo(good, "Failure")!.HeadSha;
        git.FailStatus = true;
        File.WriteAllText(Path.Combine(repository, "tracked.txt"), "changed");

        var failed = await snapshots.RefreshAsync();

        Assert.True(failed.Freshness?.LocalStale);
        Assert.Equal(head, Repo(failed, "Failure")?.HeadSha);
        Assert.Equal(0, Repo(failed, "Failure")?.DirtyCount);
        Assert.Equal("UNKNOWN", Repo(failed, "Failure")?.State);
        Assert.True(Repo(failed, "Failure")?.IsStale);
        Assert.Contains("stale", Repo(failed, "Failure")!.Flags);
        Assert.Same(failed, snapshots.Index.Snapshot);
    }

    [Fact]
    public async Task FirstScanFailure_ShowsTheDiscoveredRepositoriesAsStale()
    {
        using var workspace = new FreshnessWorkspace();
        var failedRepository = workspace.CreateRepository("InitialFailure_Impl");
        workspace.CreateRepository("InitialGood_Impl");
        var git = new ObservedGit { FailStatus = true, FailStatusPath = failedRepository };
        using var snapshots = new SnapshotService(workspace.Config, new LocalScanner(git));

        var snapshot = await snapshots.RefreshAsync();

        Assert.True(snapshot.Freshness?.LocalStale);
        Assert.Null(snapshot.Freshness?.LocalScanAt);
        Assert.Equal("UNKNOWN", Repo(snapshot, "InitialFailure")?.State);
        Assert.NotNull(Repo(snapshot, "InitialGood")?.HeadSha);
        Assert.Equal("UNKNOWN", Repo(snapshot, "InitialGood")?.State);
    }

    [Fact]
    public async Task FirstScanFailure_RetriesOnlyTheFailedRepository()
    {
        using var workspace = new FreshnessWorkspace();
        var failed = workspace.CreateRepository("InitialRetryFailed_Impl");
        var good = workspace.CreateRepository("InitialRetryGood_Impl");
        var git = new ObservedGit { FailStatus = true, FailStatusPath = failed };
        var factory = new FakeWatcherFactory();
        var clock = new AdjustableTimeProvider();
        using var snapshots = new SnapshotService(workspace.Config, new LocalScanner(git), factory.Create, clock);
        var initial = await snapshots.RefreshAsync();
        Assert.True(initial.Freshness?.LocalStale);
        Assert.Null(initial.Freshness?.LocalScanAt);
        Assert.NotNull(Repo(initial, "InitialRetryGood")?.HeadSha);
        var reads = clock.Reads;
        await EventuallyAsync(() => clock.Reads > reads, 4000);
        git.Clear();
        git.FailStatus = false;

        clock.Advance(TimeSpan.FromSeconds(16));
        await EventuallyAsync(() => snapshots.Current?.Freshness?.LocalStale == false
            && Repo(snapshots.Current, "InitialRetryFailed")?.HeadSha is not null, 10000);

        Assert.Contains(git.StatusPaths, path => SamePath(path, failed));
        Assert.DoesNotContain(git.StatusPaths, path => SamePath(path, good));
    }

    [Fact]
    public async Task IncrementalFailure_PublishesSuccessfulReposAndRetriesOnlyFailedRepos()
    {
        using var workspace = new FreshnessWorkspace();
        var failed = workspace.CreateRepository("PartialFailed_Impl");
        var good = workspace.CreateRepository("PartialGood_Impl");
        var git = new ObservedGit();
        var factory = new FakeWatcherFactory();
        using var snapshots = new SnapshotService(workspace.Config, new LocalScanner(git), factory.Create);
        var baseline = await snapshots.RefreshAsync();
        var watcher = factory.Latest!;
        git.FailStatus = true;
        git.FailStatusPath = failed;
        File.WriteAllText(Path.Combine(failed, "tracked.txt"), "failed update");
        File.WriteAllText(Path.Combine(good, "tracked.txt"), "successful update");
        watcher.Emit(Path.Combine(failed, "tracked.txt"));
        watcher.Emit(Path.Combine(good, "tracked.txt"));

        await EventuallyAsync(() => snapshots.Current?.Freshness?.LocalStale == true
            && Repo(snapshots.Current, "PartialGood")?.DirtyCount == 1, 10000);
        Assert.Equal("UNKNOWN", Repo(snapshots.Current, "PartialFailed")?.State);
        Assert.Equal(Repo(baseline, "PartialFailed")!.HeadSha, Repo(snapshots.Current, "PartialFailed")?.HeadSha);
        Assert.Equal(0, Repo(snapshots.Current, "PartialFailed")?.DirtyCount);
        Assert.Equal(Repo(baseline, "PartialFailed")?.CalcAt, Repo(snapshots.Current, "PartialFailed")?.CalcAt);
        Assert.Equal(baseline.Freshness?.LocalScanAt, snapshots.Current?.Freshness?.LocalScanAt);
        Assert.Equal("E_SCAN_FAILED", Repo(snapshots.Current, "PartialFailed")?.ErrorCode);
        Assert.NotEqual("UNKNOWN", Repo(snapshots.Current, "PartialGood")?.State);

        git.Clear();
        git.FailStatus = false;
        await EventuallyAsync(() => snapshots.Current?.Freshness?.LocalStale == false
            && Repo(snapshots.Current, "PartialFailed")?.DirtyCount == 1, 18000);
        Assert.DoesNotContain(git.StatusPaths, path => SamePath(path, good));
    }

    [Fact]
    public async Task ManualFailure_PublishesOtherRepositoriesAndRetainsFailedFacts()
    {
        using var workspace = new FreshnessWorkspace();
        var failed = workspace.CreateRepository("ManualFailed_Impl");
        var good = workspace.CreateRepository("ManualGood_Impl");
        var git = new ObservedGit();
        var factory = new FakeWatcherFactory();
        using var snapshots = new SnapshotService(workspace.Config, new LocalScanner(git), factory.Create);
        var baseline = await snapshots.RefreshAsync();
        git.FailStatus = true;
        git.FailStatusPath = failed;
        File.WriteAllText(Path.Combine(failed, "tracked.txt"), "failed update");
        File.WriteAllText(Path.Combine(good, "tracked.txt"), "successful update");

        var result = await snapshots.RefreshAsync();

        Assert.True(result.Freshness?.LocalStale);
        Assert.Equal(1, Repo(result, "ManualGood")?.DirtyCount);
        Assert.NotEqual("UNKNOWN", Repo(result, "ManualGood")?.State);
        Assert.Equal(Repo(baseline, "ManualFailed")?.HeadSha, Repo(result, "ManualFailed")?.HeadSha);
        Assert.Equal(0, Repo(result, "ManualFailed")?.DirtyCount);
        Assert.Equal("E_SCAN_FAILED", Repo(result, "ManualFailed")?.ErrorCode);
        Assert.Equal(baseline.Freshness?.LocalScanAt, result.Freshness?.LocalScanAt);

        git.Clear();
        git.FailStatus = false;
        factory.Latest!.Emit(Path.Combine(failed, "tracked.txt"));
        await EventuallyAsync(() => snapshots.Current?.Freshness?.LocalStale == false
            && Repo(snapshots.Current, "ManualFailed")?.DirtyCount == 1, 10000);
        Assert.DoesNotContain(git.StatusPaths, path => SamePath(path, good));
    }

    [Fact]
    public async Task IncompleteVerification_MarksStaleAtThirtySeconds()
    {
        using var workspace = new FreshnessWorkspace();
        workspace.CreateRepository("Age_Impl");
        var git = new ObservedGit();
        using var snapshots = new SnapshotService(workspace.Config, new LocalScanner(git));
        var good = await snapshots.RefreshAsync();
        var verifiedAt = DateTimeOffset.Parse(good.Freshness!.LocalScanAt!);
        git.BlockNextStatus();
        var refresh = snapshots.RefreshAsync();
        try
        {
            await git.StatusBlocked.Task.WaitAsync(TimeSpan.FromSeconds(10));
            await DelayUntilAsync(verifiedAt + TimeSpan.FromSeconds(29.5));
            Assert.False(snapshots.Current!.Freshness!.LocalStale);
            await DelayUntilAsync(verifiedAt + TimeSpan.FromSeconds(30.2));
            Assert.True(snapshots.Current!.Freshness!.LocalStale);
        }
        finally
        {
            git.ReleaseStatus();
            await refresh;
        }
    }

    [Fact]
    public async Task FreshnessDeadline_UsesTheInjectedClockAtTheThirtySecondBoundary()
    {
        using var workspace = new FreshnessWorkspace();
        workspace.CreateRepository("ClockAge_Impl");
        var git = new ObservedGit();
        var factory = new FakeWatcherFactory();
        var clock = new AdjustableTimeProvider();
        using var snapshots = new SnapshotService(workspace.Config, new LocalScanner(git), factory.Create, clock);
        await snapshots.RefreshAsync();
        git.BlockNextStatus();
        var refresh = snapshots.RefreshAsync();
        try
        {
            await git.StatusBlocked.Task.WaitAsync(TimeSpan.FromSeconds(10));
            clock.Advance(TimeSpan.FromSeconds(30) - TimeSpan.FromTicks(1));
            Assert.False(snapshots.Current!.Freshness!.LocalStale);
            clock.Advance(TimeSpan.FromTicks(1));
            Assert.True(snapshots.Current!.Freshness!.LocalStale);
        }
        finally
        {
            git.ReleaseStatus();
            await refresh;
        }
    }

    [Fact]
    public async Task ChangedRepositories_AreScannedWithAtMostEightConcurrentWorkers()
    {
        using var workspace = new FreshnessWorkspace();
        var repositories = Enumerable.Range(0, 12)
            .Select(index => workspace.CreateFakeRepository($"Repo{index:00}_Impl"))
            .ToArray();
        var git = new ConcurrentStatusGit();
        using var snapshots = new SnapshotService(workspace.Config, new LocalScanner(git));
        await snapshots.RefreshAsync();
        git.ResetPeak();

        foreach (var repository in repositories)
        {
            File.WriteAllText(Path.Combine(repository, "changed.txt"), "new");
        }

        await EventuallyAsync(
            () => snapshots.Current?.Components.Sum(c => c.Repos.Sum(r => r.UntrackedCount)) == 12);
        Assert.InRange(git.Peak, 2, 8);
        Assert.All(git.StatusPaths, path => Assert.Contains(repositories, repo => SamePath(path, repo)));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task WatcherFailure_ImmediatelyMarksStaleAndRebuildsTheBaseline(bool overflow)
    {
        using var workspace = new FreshnessWorkspace();
        var repository = workspace.CreateRepository("Watcher_Impl");
        var git = new ObservedGit();
        var factory = new FakeWatcherFactory();
        using var snapshots = new SnapshotService(workspace.Config, new LocalScanner(git), factory.Create);
        var good = await snapshots.RefreshAsync();
        var watcher = factory.Latest;
        Assert.NotNull(watcher);
        git.BlockNextStatus();
        File.WriteAllText(Path.Combine(repository, "tracked.txt"), "changed");

        watcher!.Fail(overflow
            ? new InternalBufferOverflowException("injected overflow")
            : new IOException("injected watcher error"));

        Assert.True(snapshots.Current!.Freshness!.LocalStale);
        Assert.Equal(Repo(good, "Watcher")!.HeadSha, Repo(snapshots.Current, "Watcher")!.HeadSha);
        try
        {
            await git.StatusBlocked.Task.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.True(watcher.Disposed);
            Assert.NotSame(watcher, factory.Latest);
        }
        finally
        {
            git.ReleaseStatus();
        }

        await EventuallyAsync(
            () => Repo(snapshots.Current, "Watcher")?.DirtyCount == 1
                && snapshots.Current?.Freshness?.LocalStale == false);
        Assert.Same(snapshots.Current, snapshots.Index.Snapshot);
    }

    [Fact]
    public async Task InvalidationDuringManualScan_DoesNotPublishTheObsoleteScan()
    {
        using var workspace = new FreshnessWorkspace();
        var repository = workspace.CreateRepository("Race_Impl");
        var git = new ObservedGit();
        using var snapshots = new SnapshotService(workspace.Config, new LocalScanner(git));
        await snapshots.RefreshAsync();
        git.BlockNextStatus();

        var refresh = snapshots.RefreshAsync();
        await git.StatusBlocked.Task.WaitAsync(TimeSpan.FromSeconds(10));
        File.WriteAllText(Path.Combine(repository, "tracked.txt"), "after scan began");
        snapshots.Invalidate();
        git.ReleaseStatus();
        var result = await refresh;

        Assert.Equal(1, Repo(result, "Race")?.DirtyCount);
        Assert.Same(result, snapshots.Current);
        Assert.Same(result, snapshots.Index.Snapshot);
    }

    [Fact]
    public async Task InvalidationDuringManualScan_DoesNotQueueAnotherFullRefresh()
    {
        using var workspace = new FreshnessWorkspace();
        var repository = workspace.CreateRepository("CoalescedManual_Impl");
        var git = new ObservedGit();
        var factory = new FakeWatcherFactory();
        using var snapshots = new SnapshotService(workspace.Config, new LocalScanner(git), factory.Create);
        await snapshots.RefreshAsync();
        git.Clear();
        git.BlockNextStatus();

        var refresh = snapshots.RefreshAsync();
        await git.StatusBlocked.Task.WaitAsync(TimeSpan.FromSeconds(10));
        File.WriteAllText(Path.Combine(repository, "tracked.txt"), "after the obsolete scan");
        snapshots.Invalidate();
        git.ReleaseStatus();
        var result = await refresh;
        await Task.Delay(TimeSpan.FromSeconds(2));

        Assert.Equal(1, Repo(result, "CoalescedManual")?.DirtyCount);
        Assert.Equal(2, git.StatusPaths.Count);
    }

    [Fact]
    public async Task DisposeDuringScan_PreventsPublicationAfterShutdown()
    {
        using var workspace = new FreshnessWorkspace();
        workspace.CreateRepository("Shutdown_Impl");
        var git = new ObservedGit();
        var snapshots = new SnapshotService(workspace.Config, new LocalScanner(git));
        var before = await snapshots.RefreshAsync();
        git.BlockNextStatus();
        var refresh = snapshots.RefreshAsync();
        await git.StatusBlocked.Task.WaitAsync(TimeSpan.FromSeconds(10));

        snapshots.Dispose();
        git.ReleaseStatus();
        try
        {
            await refresh;
        }
        catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException)
        {
        }

        Assert.Same(before, snapshots.Current);
        Assert.Same(before, snapshots.Index.Snapshot);
    }

    [Fact]
    public async Task DisposeDuringBackgroundScan_CancelsWorkerWithoutPublishing()
    {
        using var workspace = new FreshnessWorkspace();
        var repository = workspace.CreateRepository("BackgroundShutdown_Impl");
        var git = new ObservedGit();
        var factory = new FakeWatcherFactory();
        var snapshots = new SnapshotService(workspace.Config, new LocalScanner(git), factory.Create);
        var before = await snapshots.RefreshAsync();
        git.BlockNextStatus();
        File.WriteAllText(Path.Combine(repository, "tracked.txt"), "changed");
        factory.Latest!.Emit(Path.Combine(repository, "tracked.txt"));
        await git.StatusBlocked.Task.WaitAsync(TimeSpan.FromSeconds(10));

        await Task.Run(snapshots.Dispose).WaitAsync(TimeSpan.FromSeconds(5));
        git.ReleaseStatus();

        Assert.True(factory.Latest.Disposed);
        Assert.Same(before, snapshots.Current);
        Assert.Same(before, snapshots.Index.Snapshot);
    }

    private static RepoDto? Repo(SnapshotDto? snapshot, string component) =>
        snapshot?.Components.FirstOrDefault(c => c.ComponentId == component)?.Repos
            .FirstOrDefault(r => r.RepoType == "IMPL");

    private static bool SamePath(string left, string right) =>
        string.Equals(Path.GetFullPath(left), Path.GetFullPath(right), StringComparison.OrdinalIgnoreCase);

    private static async Task EventuallyAsync(Func<bool> condition, int timeoutMilliseconds = 5000)
    {
        var timer = Stopwatch.StartNew();
        while (!condition() && timer.ElapsedMilliseconds < timeoutMilliseconds)
        {
            await Task.Delay(50);
        }

        Assert.True(condition(), $"Expected state was not published within {timeoutMilliseconds} ms.");
    }

    private static async Task DelayUntilAsync(DateTimeOffset deadline)
    {
        var delay = deadline - DateTimeOffset.UtcNow;
        if (delay > TimeSpan.Zero)
        {
            await Task.Delay(delay);
        }
    }

    private static Task VerifyLocalAsync(SnapshotService snapshots, params string[] paths)
    {
        var method = typeof(SnapshotService).GetMethod("RefreshLocalAsync",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
        var batch = new LocalRefreshBatch(paths, false, true, false, false, false);
        return (Task)method.Invoke(snapshots, new object[] { batch, CancellationToken.None })!;
    }

    [DllImport("kernel32.dll", EntryPoint = "CreateHardLinkW", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreateHardLink(string link, string target, IntPtr securityAttributes);

    private sealed class IsolatedExcludesGit : GitCli, ILocalGitEnvironment
    {
        private readonly Dictionary<string, string> _environment;
        private readonly string _configFile;
        private readonly ConcurrentQueue<string> _statusPaths = new();
        private TaskCompletionSource _releaseStatus = NewSignal();
        private int _blockNextStatus;
        private int _configurationQueries;

        public IsolatedExcludesGit(FreshnessWorkspace workspace)
        {
            var home = Directory.GetParent(workspace.Root)!.FullName;
            _configFile = Path.Combine(home, "isolated.gitconfig");
            ExcludesFile = Path.Combine(home, "global.ignore");
            XdgExcludesFile = Path.Combine(home, "xdg", "git", "ignore");
            File.WriteAllText(ExcludesFile, "*.bin\n");
            SetExcludesFile(ExcludesFile);
            _environment = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["HOME"] = home,
                ["XDG_CONFIG_HOME"] = Path.Combine(home, "xdg"),
                ["GIT_CONFIG_GLOBAL"] = _configFile,
                ["GIT_CONFIG_NOSYSTEM"] = "1",
                ["GIT_CONFIG_COUNT"] = "0"
            };
        }

        public string ExcludesFile { get; }
        public string XdgExcludesFile { get; }
        public bool HideConfigLocationVariables { get; init; }
        public int ConfigurationQueries => Volatile.Read(ref _configurationQueries);
        public IReadOnlyCollection<string> StatusPaths => _statusPaths.ToArray();
        public TaskCompletionSource StatusBlocked { get; private set; } = NewSignal();

        public string? GetGitEnvironmentVariable(string name) =>
            _environment.TryGetValue(name, out var value) ? value : Environment.GetEnvironmentVariable(name);

        public void SetExcludesFile(string path)
        {
            var value = path.Replace('\\', '/').Replace("\"", "\\\"", StringComparison.Ordinal);
            SetGlobalConfig($"[core]\n\texcludesFile = \"{value}\"\n");
        }

        public void SetGlobalConfig(string contents) => File.WriteAllText(_configFile, contents);

        public void ClearStatusPaths()
        {
            while (_statusPaths.TryDequeue(out _)) { }
        }

        public void BlockNextStatus()
        {
            StatusBlocked = NewSignal();
            _releaseStatus = NewSignal();
            Interlocked.Exchange(ref _blockNextStatus, 1);
        }

        public void ReleaseStatus() => _releaseStatus.TrySetResult();

        public async Task<string> CreateRepositoryAsync(FreshnessWorkspace workspace, string name)
        {
            var repository = Path.Combine(workspace.Root, name);
            Directory.CreateDirectory(repository);
            await RunRequiredAsync(repository, "init", "-q");
            await RunRequiredAsync(repository, "config", "--local", "user.name", "Test");
            await RunRequiredAsync(repository, "config", "--local", "user.email", "test@example.com");
            File.WriteAllText(Path.Combine(repository, "tracked.txt"), "initial");
            await RunRequiredAsync(repository, "add", "tracked.txt");
            await RunRequiredAsync(repository, "-c", "commit.gpgsign=false", "commit", "-q", "-m", "initial");
            await RunRequiredAsync(repository, "remote", "add", "origin", $"https://example.test/team/{name}.git");
            return repository;
        }

        public override async Task<GitResult> RunAsync(
            string workingDirectory,
            IReadOnlyList<string> arguments,
            CancellationToken cancellationToken = default,
            TimeSpan? timeout = null,
            IReadOnlyDictionary<string, string>? extraEnvironment = null)
        {
            var environment = new Dictionary<string, string>(_environment, StringComparer.OrdinalIgnoreCase);
            if (extraEnvironment is not null)
            {
                foreach (var (key, value) in extraEnvironment) environment[key] = value;
            }

            var isStatus = arguments.Count > 0 && arguments[0] == "status";
            if (isStatus) _statusPaths.Enqueue(workingDirectory);
            if (arguments.Count > 0 && arguments[0] == "-c" && arguments.Contains("--show-origin"))
                Interlocked.Increment(ref _configurationQueries);
            var result = await base.RunAsync(workingDirectory, arguments, cancellationToken, timeout, environment);
            if (HideConfigLocationVariables && arguments.Count > 0 && arguments[0] == "var" && result.Success)
            {
                var lines = result.Stdout.Split('\n')
                    .Where(line => !line.StartsWith("GIT_CONFIG_GLOBAL=", StringComparison.Ordinal)
                        && !line.StartsWith("GIT_CONFIG_SYSTEM=", StringComparison.Ordinal));
                result = result with { Stdout = string.Join('\n', lines) };
            }
            if (isStatus && Interlocked.Exchange(ref _blockNextStatus, 0) == 1)
            {
                StatusBlocked.TrySetResult();
                await _releaseStatus.Task.WaitAsync(cancellationToken);
            }

            return result;
        }

        private async Task RunRequiredAsync(string repository, params string[] arguments)
        {
            var result = await RunAsync(repository, arguments);
            Assert.True(result.Success, result.Stderr);
        }

        private static TaskCompletionSource NewSignal() =>
            new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private sealed class FreshnessWorkspace : IDisposable
    {
        private readonly TempWorkspace _fixture = new();
        private string _base => _fixture.Root;

        public FreshnessWorkspace()
        {
            Root = Path.Combine(_base, "workspace");
            Directory.CreateDirectory(Root);
        }

        public string Root { get; }
        public AppConfig Config => new() { WorkspaceRoot = Root };

        public AppConfig RouterConfig()
        {
            var blockedDatabaseDirectory = Path.Combine(_base, "database-unavailable");
            File.WriteAllText(blockedDatabaseDirectory, "not a directory");
            return Config with
            {
                AuditRoot = Path.Combine(_base, "audit"),
                JobsRoot = Path.Combine(_base, "jobs"),
                DatabasePath = Path.Combine(blockedDatabaseDirectory, "audit.db"),
                ExportsRoot = Path.Combine(_base, "exports"),
                JournalRoot = Path.Combine(_base, "journal")
            };
        }

        public string CreateRepository(string name)
        {
            var path = CreateRepositoryAt(Path.Combine(Root, name));
            TestGit.Run(path, "remote", "add", "origin", $"https://example.test/team/{name}.git");
            return path;
        }

        public string CreateSourceRepository(string name) => CreateRepositoryAt(Path.Combine(_base, name));

        public string CreateFakeRepository(string name)
        {
            var path = Path.Combine(Root, name);
            Directory.CreateDirectory(Path.Combine(path, ".git"));
            return path;
        }

        private static string CreateRepositoryAt(string path)
        {
            TestGit.InitRepo(path);
            File.WriteAllText(Path.Combine(path, "tracked.txt"), "initial");
            TestGit.CommitAll(path, "initial");
            return path;
        }

        public void Dispose()
        {
            try
            {
                if (Directory.Exists(_base))
                {
                    foreach (var file in Directory.EnumerateFiles(_base, "*", SearchOption.AllDirectories))
                    {
                        File.SetAttributes(file, File.GetAttributes(file) & ~FileAttributes.ReadOnly);
                    }

                    Directory.Delete(_base, recursive: true);
                }
            }
            finally
            {
                _fixture.Dispose();
            }
        }
    }

    private sealed class ObservedGit : GitCli
    {
        private readonly ConcurrentQueue<string> _statusPaths = new();
        private TaskCompletionSource _releaseStatus = NewSignal();
        private int _blockNextStatus;
        private string? _blockStatusPath;

        public bool FailStatus { get; set; }
        public string? FailStatusPath { get; set; }
        public TaskCompletionSource StatusBlocked { get; private set; } = NewSignal();
        public IReadOnlyCollection<string> StatusPaths => _statusPaths.ToArray();

        public void Clear()
        {
            while (_statusPaths.TryDequeue(out _))
            {
            }
        }

        public void BlockNextStatus(string? path = null)
        {
            StatusBlocked = NewSignal();
            _releaseStatus = NewSignal();
            _blockStatusPath = path;
            Interlocked.Exchange(ref _blockNextStatus, 1);
        }

        public void ReleaseStatus() => _releaseStatus.TrySetResult();

        public override async Task<GitResult> RunAsync(
            string workingDirectory,
            IReadOnlyList<string> arguments,
            CancellationToken cancellationToken = default,
            TimeSpan? timeout = null,
            IReadOnlyDictionary<string, string>? extraEnvironment = null)
        {
            var isStatus = arguments.Count > 0 && arguments[0] == "status";
            if (isStatus)
            {
                _statusPaths.Enqueue(workingDirectory);
                if (FailStatus && (FailStatusPath is null || SamePath(FailStatusPath, workingDirectory)))
                {
                    return GitResult.Fail("injected status failure");
                }
            }

            var result = await base.RunAsync(workingDirectory, arguments, cancellationToken, timeout, extraEnvironment);
            if (isStatus && (_blockStatusPath is null || SamePath(_blockStatusPath, workingDirectory))
                && Interlocked.Exchange(ref _blockNextStatus, 0) == 1)
            {
                StatusBlocked.TrySetResult();
                await _releaseStatus.Task.WaitAsync(cancellationToken);
            }

            return result;
        }

        private static TaskCompletionSource NewSignal() =>
            new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private sealed class InvalidateOnStatusGit : GitCli
    {
        public Action? OnStatus { get; set; }

        public override async Task<GitResult> RunAsync(
            string workingDirectory,
            IReadOnlyList<string> arguments,
            CancellationToken cancellationToken = default,
            TimeSpan? timeout = null,
            IReadOnlyDictionary<string, string>? extraEnvironment = null)
        {
            var result = await base.RunAsync(
                workingDirectory, arguments, cancellationToken, timeout, extraEnvironment);
            if (arguments.Count > 0 && arguments[0] == "status") OnStatus?.Invoke();
            return result;
        }
    }

    private sealed class ConcurrentStatusGit : GitCli
    {
        private readonly ConcurrentQueue<string> _statusPaths = new();
        private int _active;
        private int _peak;

        public int Peak => Volatile.Read(ref _peak);
        public IReadOnlyCollection<string> StatusPaths => _statusPaths.ToArray();

        public void ResetPeak()
        {
            Volatile.Write(ref _peak, 0);
            while (_statusPaths.TryDequeue(out _))
            {
            }
        }

        public override async Task<GitResult> RunAsync(
            string workingDirectory,
            IReadOnlyList<string> arguments,
            CancellationToken cancellationToken = default,
            TimeSpan? timeout = null,
            IReadOnlyDictionary<string, string>? extraEnvironment = null)
        {
            if (arguments[0] == "var" || (arguments[0] == "-c" && arguments.Contains("config")))
            {
                return await base.RunAsync(workingDirectory, arguments, cancellationToken, timeout, extraEnvironment);
            }

            if (arguments[0] == "status")
            {
                _statusPaths.Enqueue(workingDirectory);
                var active = Interlocked.Increment(ref _active);
                int peak;
                do
                {
                    peak = Volatile.Read(ref _peak);
                }
                while (active > peak && Interlocked.CompareExchange(ref _peak, active, peak) != peak);

                try
                {
                    await Task.Delay(100, cancellationToken);
                    var untracked = File.Exists(Path.Combine(workingDirectory, "changed.txt")) ? "? changed.txt\n" : "";
                    return new GitResult(0, $"# branch.oid {new string('a', 40)}\n# branch.head main\n{untracked}", "");
                }
                finally
                {
                    Interlocked.Decrement(ref _active);
                }
            }

            if (arguments[0] == "rev-parse" && arguments.Contains("--show-toplevel"))
            {
                return new GitResult(0, workingDirectory, "");
            }

            if (arguments[0] == "remote" && arguments.Contains("get-url"))
            {
                return new GitResult(0, $"https://example.test/team/{Path.GetFileName(workingDirectory)}.git", "");
            }

            return arguments[0] switch
            {
                "remote" => new GitResult(0, "origin\n", ""),
                "tag" => new GitResult(0, "", ""),
                "for-each-ref" => new GitResult(0, "", ""),
                _ => new GitResult(1, "", "")
            };
        }
    }

    private sealed class FakeWatcherFactory
    {
        private readonly object _sync = new();
        private readonly List<FakeWatcher> _watchers = new();

        public FakeWatcher? Latest
        {
            get
            {
                lock (_sync) return _watchers.LastOrDefault();
            }
        }

        public ILocalWorkspaceWatcher Create(string root)
        {
            var watcher = new FakeWatcher();
            lock (_sync) _watchers.Add(watcher);
            return watcher;
        }
    }

    private sealed class FakeWatcher : ILocalWorkspaceWatcher
    {
        public event Action<string>? Changed;
        public event Action<Exception>? Error;
        public bool Disposed { get; private set; }
        public void Start() { }
        public void Fail(Exception error) => Error?.Invoke(error);
        public void Emit(string path) => Changed?.Invoke(path);
        public void Dispose() => Disposed = true;
    }

    private sealed class RecordingWatcherFactory
    {
        private readonly ConcurrentQueue<string> _paths = new();
        public IReadOnlyCollection<string> Paths => _paths.ToArray();

        public ILocalWorkspaceWatcher Create(string root) => new RecordingWatcher(root, _paths);

        public void Clear()
        {
            while (_paths.TryDequeue(out _))
            {
            }
        }
    }

    private sealed class RecordingWatcher : ILocalWorkspaceWatcher
    {
        private readonly FileSystemWorkspaceWatcher _inner;

        public RecordingWatcher(string root, ConcurrentQueue<string> paths)
        {
            _inner = new FileSystemWorkspaceWatcher(root);
            _inner.Changed += path =>
            {
                paths.Enqueue(path);
                Changed?.Invoke(path);
            };
            _inner.Error += error => Error?.Invoke(error);
        }

        public event Action<string>? Changed;
        public event Action<Exception>? Error;
        public void Start() => _inner.Start();
        public void Dispose() => _inner.Dispose();
    }

    private sealed class AdjustableTimeProvider : TimeProvider
    {
        private long _utcTicks = DateTimeOffset.UtcNow.UtcTicks;
        private int _reads;
        public TaskCompletionSource Observed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int Reads => Volatile.Read(ref _reads);

        public override DateTimeOffset GetUtcNow()
        {
            var ticks = Interlocked.Read(ref _utcTicks);
            Interlocked.Increment(ref _reads);
            Observed.TrySetResult();
            return new DateTimeOffset(ticks, TimeSpan.Zero);
        }

        public void Advance(TimeSpan duration) => Interlocked.Add(ref _utcTicks, duration.Ticks);
    }
}
