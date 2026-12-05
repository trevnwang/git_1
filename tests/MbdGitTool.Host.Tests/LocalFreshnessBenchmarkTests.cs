using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using MbdGitTool.Core.Domain;
using MbdGitTool.Host.Services;
using Xunit.Abstractions;

namespace MbdGitTool.Host.Tests;

[Collection("Local freshness performance")]
public sealed class LocalFreshnessBenchmarkTests(ITestOutputHelper output)
{
    [Fact]
    [Trait("Category", "Performance")]
    public async Task FourHundredRepositories_FingerprintAndTwentyChangedDeepScans()
    {
        using var sandbox = new TempWorkspace();
        var fixture = sandbox.Root;
        var root = Path.Combine(fixture, "workspace");
        var template = Path.Combine(fixture, "template");
        Directory.CreateDirectory(root);
        try
        {
            TestGit.InitRepo(template);
            File.WriteAllText(Path.Combine(template, "tracked.txt"), "initial");
            TestGit.CommitAll(template, "initial");
            TestGit.Run(template, "remote", "add", "origin", "https://example.test/team/Bench000_Impl.git");
            var hooks = Path.Combine(template, ".git", "hooks");
            if (Directory.Exists(hooks)) Directory.Delete(hooks, recursive: true);

            var repositories = Enumerable.Range(0, 400)
                .Select(index => Path.Combine(root, $"Bench{index:000}_Impl")).ToArray();
            for (var index = 0; index < repositories.Length; index++)
            {
                CopyDirectory(template, repositories[index]);
                var config = Path.Combine(repositories[index], ".git", "config");
                File.WriteAllText(config, File.ReadAllText(config).Replace(
                    "Bench000_Impl.git", $"Bench{index:000}_Impl.git", StringComparison.Ordinal));
            }

            var targets = repositories.Select(LocalFingerprintTarget.Create).ToArray();
            var stopwatch = Stopwatch.StartNew();
            var baseline = targets.Select(target => target.Read()).ToArray();
            stopwatch.Stop();
            var firstFingerprintMs = stopwatch.Elapsed.TotalMilliseconds;

            foreach (var repository in repositories.Take(20))
            {
                File.WriteAllText(Path.Combine(repository, "tracked.txt"), "changed for benchmark");
                TestGit.Run(repository, "add", "tracked.txt");
            }

            for (var iteration = 0; iteration < 3; iteration++)
                foreach (var target in targets) _ = target.Read();

            var measurements = new double[10];
            LocalFingerprint[] after = Array.Empty<LocalFingerprint>();
            for (var iteration = 0; iteration < measurements.Length; iteration++)
            {
                stopwatch.Restart();
                after = targets.Select(target => target.Read()).ToArray();
                stopwatch.Stop();
                measurements[iteration] = stopwatch.Elapsed.TotalMilliseconds;
            }

            var sortedMeasurements = measurements.OrderBy(value => value).ToArray();
            var fingerprintP95 = sortedMeasurements[(int)Math.Ceiling(sortedMeasurements.Length * 0.95) - 1];
            var changed = Enumerable.Range(0, repositories.Length)
                .Where(index => baseline[index] != after[index])
                .Select(index => repositories[index]).ToArray();
            Assert.Equal(20, changed.Length);

            stopwatch.Restart();
            var scan = await new LocalScanner().ScanDirectoriesAsync(
                root, new AppConfig { WorkspaceRoot = root }, changed);
            stopwatch.Stop();
            var scanMs = stopwatch.Elapsed.TotalMilliseconds;
            var accounting = new GitProcessAccounting();
            var accountedScan = await new LocalScanner(accounting).ScanDirectoriesAsync(
                root, new AppConfig { WorkspaceRoot = root }, changed);
            output.WriteLine(
                $"400 real repositories: initial fingerprint={firstFingerprintMs:F2} ms; " +
                $"10 changed fingerprints=[{string.Join(", ", measurements.Select(value => value.ToString("F2")))}] ms; " +
                $"P95={fingerprintP95:F2} ms; 20 real deep scans={scanMs:F2} ms; " +
                $"accounted repeat={accounting.Measurements.Count} GitCli invocations, " +
                $"{accounting.Measurements.Sum(item => item.TotalProcesses)} total OS job processes.");

            var snapshotGit = new GitProcessAccounting { CaptureJobProcesses = false };
            using var snapshots = new SnapshotService(
                new AppConfig { WorkspaceRoot = root }, new LocalScanner(snapshotGit), _ => new InertWatcher(), new FrozenClock());
            stopwatch.Restart();
            var initial = await snapshots.RefreshAsync();
            stopwatch.Stop();
            var baselineMs = stopwatch.Elapsed.TotalMilliseconds;
            var baselineInvocations = snapshotGit.Invocations;
            Assert.False(initial.Freshness!.LocalStale);
            Assert.Equal(400, initial.Counts?.Repos);

            var completeChecks = new double[10];
            for (var iteration = 0; iteration < completeChecks.Length; iteration++)
            {
                stopwatch.Restart();
                await RunVerificationBatchAsync(snapshots);
                stopwatch.Stop();
                completeChecks[iteration] = stopwatch.Elapsed.TotalMilliseconds;
            }
            Assert.Equal(baselineInvocations, snapshotGit.Invocations);
            var completeP95 = completeChecks.OrderBy(value => value).ToArray()
                [(int)Math.Ceiling(completeChecks.Length * 0.95) - 1];

            foreach (var repository in repositories.Take(20))
            {
                File.WriteAllText(Path.Combine(repository, "another.txt"), "changed for complete pass");
                TestGit.Run(repository, "add", "another.txt");
            }
            stopwatch.Restart();
            await RunVerificationBatchAsync(snapshots);
            stopwatch.Stop();
            var completePassMs = stopwatch.Elapsed.TotalMilliseconds;
            var completeInvocations = snapshotGit.Invocations - baselineInvocations;
            output.WriteLine(
                $"400-repository complete snapshot baseline={baselineMs:F2} ms with {baselineInvocations} GitCli invocations; " +
                $"10 complete post-baseline checks (including Git config/ignore content)=[{string.Join(", ", completeChecks.Select(value => value.ToString("F2")))}] ms; " +
                $"P95={completeP95:F2} ms with no Git processes; " +
                $"20-repository complete changed pass={completePassMs:F2} ms with {completeInvocations} GitCli invocations.");
            Assert.Equal(20, snapshots.Current!.Components.SelectMany(component => component.Repos)
                .Count(repo => repo.StagedCount == 2));
            Assert.True(completeP95 < 300, $"Complete 400-repo fingerprint P95: {completeP95:F2} ms");
            Assert.True(completePassMs <= 4000, $"20-repository complete changed pass: {completePassMs:F2} ms");
            Assert.True(scan.Succeeded);
            Assert.True(accountedScan.Succeeded);
            Assert.Equal(20, scan.Repos.Count);
            Assert.All(scan.Repos, repo => Assert.Equal(1, repo.Facts.StagedCount));
            Assert.True(fingerprintP95 < 300, $"Changed 400-repo fingerprint P95: {fingerprintP95:F2} ms");
            Assert.True(scanMs <= 4000, $"20 changed repositories deep scan: {scanMs:F2} ms");
        }
        finally
        {
            if (Directory.Exists(fixture))
            {
                foreach (var file in Directory.EnumerateFiles(fixture, "*", SearchOption.AllDirectories))
                {
                    File.SetAttributes(file, File.GetAttributes(file) & ~FileAttributes.ReadOnly);
                }

                Directory.Delete(fixture, recursive: true);
            }
        }
    }

    [Fact]
    [Trait("Category", "Performance")]
    public async Task FourHundredLinkedWorktrees_FingerprintAndCompleteTwentyChangedPass()
    {
        using var sandbox = new TempWorkspace();
        var fixture = sandbox.Root;
        var root = Path.Combine(fixture, "workspace");
        var template = Path.Combine(fixture, "template");
        Directory.CreateDirectory(root);
        try
        {
            TestGit.InitRepo(template);
            File.WriteAllText(Path.Combine(template, "tracked.txt"), "initial");
            TestGit.CommitAll(template, "initial");
            TestGit.Run(template, "remote", "add", "origin", "https://example.test/team/Linked000_Impl.git");
            var hooks = Path.Combine(template, ".git", "hooks");
            if (Directory.Exists(hooks)) Directory.Delete(hooks, recursive: true);
            var head = TestGit.Capture(template, "rev-parse", "HEAD");
            var repositories = Enumerable.Range(0, 400)
                .Select(index => Path.Combine(root, $"Linked{index:000}_Impl")).ToArray();
            Parallel.For(0, repositories.Length, new ParallelOptions { MaxDegreeOfParallelism = 8 }, index =>
            {
                var source = Path.Combine(fixture, "sources", $"Source{index:000}");
                CopyDirectory(template, source);
                var config = Path.Combine(source, ".git", "config");
                File.WriteAllText(config, File.ReadAllText(config).Replace(
                    "Linked000_Impl.git", $"Linked{index:000}_Impl.git", StringComparison.Ordinal));
                var remoteRefs = Path.Combine(source, ".git", "refs", "remotes", "origin");
                Directory.CreateDirectory(remoteRefs);
                File.WriteAllText(Path.Combine(remoteRefs, $"work{index:000}"), head + "\n");
                TestGit.Run(source, "worktree", "add", "-q", "-b", $"work{index:000}", repositories[index], "HEAD");
                File.AppendAllText(config,
                    $"\n[branch \"work{index:000}\"]\n\tremote = origin\n\tmerge = refs/heads/work{index:000}\n");
            });
            Assert.All(repositories, repository => Assert.True(File.Exists(Path.Combine(repository, ".git"))));

            var targets = repositories.Select((repository, index) => LocalFingerprintTarget.Create(
                repository, new RepoFacts
                {
                    Branch = $"work{index:000}",
                    UpstreamRef = $"refs/remotes/origin/work{index:000}"
                })).ToArray();
            var stopwatch = Stopwatch.StartNew();
            var baseline = targets.Select(target => (target.Read(), target.ReadWorktreeSupplement())).ToArray();
            stopwatch.Stop();
            var firstFingerprintMs = stopwatch.Elapsed.TotalMilliseconds;
            long metadataReads;
            using (var counter = new LocalFreshnessTests.FingerprintStatCounter())
            {
                foreach (var target in targets)
                {
                    _ = target.Read();
                    _ = target.ReadWorktreeSupplement();
                }
                metadataReads = counter.Count;
            }

            var git = new GitProcessAccounting { CaptureJobProcesses = false };
            using var snapshots = new SnapshotService(
                new AppConfig { WorkspaceRoot = root }, new LocalScanner(git), _ => new InertWatcher(), new FrozenClock());
            var initial = await snapshots.RefreshAsync();
            Assert.Equal(400, initial.Counts?.Repos);
            foreach (var repository in repositories.Take(20))
            {
                File.WriteAllText(Path.Combine(repository, "tracked.txt"), "first change");
                TestGit.Run(repository, "add", "tracked.txt");
            }

            for (var iteration = 0; iteration < 3; iteration++)
            {
                foreach (var target in targets)
                {
                    _ = target.Read();
                    _ = target.ReadWorktreeSupplement();
                }
            }

            var measurements = new double[10];
            (LocalFingerprint, LocalWorktreeFingerprint)[] after = Array.Empty<(LocalFingerprint, LocalWorktreeFingerprint)>();
            for (var iteration = 0; iteration < measurements.Length; iteration++)
            {
                stopwatch.Restart();
                after = targets.Select(target => (target.Read(), target.ReadWorktreeSupplement())).ToArray();
                stopwatch.Stop();
                measurements[iteration] = stopwatch.Elapsed.TotalMilliseconds;
            }
            var fingerprintP95 = measurements.OrderBy(value => value).ToArray()
                [(int)Math.Ceiling(measurements.Length * 0.95) - 1];
            Assert.Equal(20, Enumerable.Range(0, repositories.Length).Count(index => baseline[index] != after[index]));
            var invocationStart = git.Invocations;
            stopwatch.Restart();
            await RunVerificationBatchAsync(snapshots);
            stopwatch.Stop();
            var passMs = stopwatch.Elapsed.TotalMilliseconds;
            var passInvocations = git.Invocations - invocationStart;
            output.WriteLine(
                $"After real verification: elapsed={passMs:F2} ms, git invocations={passInvocations}, " +
                $"initial error={initial.Error ?? "(none)"}, current error={snapshots.Current!.Error ?? "(none)"}, " +
                $"stale={snapshots.Current.Freshness?.LocalStale}; " +
                string.Join("; ", snapshots.Current.Components.Take(2).Select(component =>
                    $"{component.ComponentId}: {string.Join(", ", component.Repos.Select(repo => $"{repo.State}/{repo.StagedCount}/{repo.ErrorCode}"))}")));
            Assert.Equal(20, snapshots.Current!.Components.SelectMany(component => component.Repos)
                .Count(repo => repo.StagedCount == 1));

            foreach (var repository in repositories.Take(20))
            {
                File.WriteAllText(Path.Combine(repository, "tracked.txt"), "second change");
                TestGit.Run(repository, "add", "tracked.txt");
            }
            git.CaptureJobProcesses = true;
            stopwatch.Restart();
            await RunVerificationBatchAsync(snapshots);
            stopwatch.Stop();
            var instrumentedMs = stopwatch.Elapsed.TotalMilliseconds;
            var jobProcesses = git.Measurements.Sum(item => item.TotalProcesses);
            output.WriteLine(
                $"400 real linked worktrees (each with upstream): initial fingerprint={firstFingerprintMs:F2} ms; " +
                $"10 changed fingerprints=[{string.Join(", ", measurements.Select(value => value.ToString("F2")))}] ms; " +
                $"P95={fingerprintP95:F2} ms; metadata requests={metadataReads} ({metadataReads / 400.0:F2}/worktree); " +
                $"20-worktree complete verification+deep-scan+publication={passMs:F2} ms with {passInvocations} GitCli invocations; " +
                $"instrumented repeat={instrumentedMs:F2} ms, {git.Measurements.Count} GitCli invocations, {jobProcesses} total OS job processes.");
            Assert.Equal(20, snapshots.Current!.Components.SelectMany(component => component.Repos)
                .Count(repo => repo.StagedCount == 1));
            Assert.True(fingerprintP95 < 300, $"Changed 400-worktree fingerprint P95: {fingerprintP95:F2} ms");
            Assert.True(passMs <= 4000, $"20-worktree complete changed pass: {passMs:F2} ms");
        }
        finally
        {
            if (Directory.Exists(fixture))
            {
                foreach (var file in Directory.EnumerateFiles(fixture, "*", SearchOption.AllDirectories))
                {
                    File.SetAttributes(file, File.GetAttributes(file) & ~FileAttributes.ReadOnly);
                }
                Directory.Delete(fixture, recursive: true);
            }
        }
    }

    private static Task RunVerificationBatchAsync(SnapshotService snapshots)
    {
        var method = typeof(SnapshotService).GetMethod(
            "RefreshLocalAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var batch = new LocalRefreshBatch(Array.Empty<string>(), false, true, false, false, false);
        return (Task)method.Invoke(snapshots, new object[] { batch, CancellationToken.None })!;
    }

    private sealed class FrozenClock : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => DateTimeOffset.UnixEpoch;
    }

    private sealed class InertWatcher : ILocalWorkspaceWatcher
    {
        public event Action<string>? Changed { add { } remove { } }
        public event Action<Exception>? Error { add { } remove { } }
        public void Start() { }
        public void Dispose() { }
    }

    private static void CopyDirectory(string source, string destination)
    {
        Directory.CreateDirectory(destination);
        foreach (var file in Directory.EnumerateFiles(source))
        {
            File.Copy(file, Path.Combine(destination, Path.GetFileName(file)));
        }

        foreach (var directory in Directory.EnumerateDirectories(source))
        {
            CopyDirectory(directory, Path.Combine(destination, Path.GetFileName(directory)));
        }
    }
}

[CollectionDefinition("Local freshness performance", DisableParallelization = true)]
public sealed class LocalFreshnessPerformanceCollection { }
