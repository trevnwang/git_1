using System.Diagnostics;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using MbdGitTool.Core.Domain;
using MbdGitTool.Host.Services;

namespace MbdGitTool.Host.Tests;

public sealed class GitCliOwnershipTests
{
    [Fact]
    public async Task RunAsync_ExplicitlyConfiguredJunctionWorkspace_AllowsGitOwnershipCheck()
    {
        using var workspace = new TempWorkspace();
        var physicalRoot = workspace.Dir("physical");
        var repository = Path.Combine(physicalRoot, "CF100A_Demo_Impl");
        TestGit.InitRepo(repository);
        TestGit.Run(repository, "remote", "add", "origin",
            "https://gitea.example.test/RTCRepos/CF100A_Demo_Impl.git");

        var junctionRoot = workspace.PathFor("workspace-link");
        if (!TryCreateJunction(junctionRoot, physicalRoot))
            return;

        var git = new GitCli(junctionRoot);
        var result = await git.RunAsync(
            Path.Combine(junctionRoot, "CF100A_Demo_Impl"),
            new[] { "remote", "get-url", "origin" },
            CancellationToken.None,
            extraEnvironment: new Dictionary<string, string>
            {
                ["GIT_TEST_ASSUME_DIFFERENT_OWNER"] = "1"
            });

        Assert.True(result.Success, result.Stderr);
        Assert.Equal("https://gitea.example.test/RTCRepos/CF100A_Demo_Impl.git", result.TrimmedStdout);

        var outsideRepository = workspace.Dir("outside", "CF101A_Other_Impl");
        TestGit.InitRepo(outsideRepository);
        var outsideResult = await git.RunAsync(
            outsideRepository,
            new[] { "status", "--porcelain=v2" },
            CancellationToken.None,
            extraEnvironment: new Dictionary<string, string>
            {
                ["GIT_TEST_ASSUME_DIFFERENT_OWNER"] = "1"
            });
        Assert.False(outsideResult.Success);
        Assert.Contains("dubious ownership", outsideResult.Stderr, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Snapshot_JunctionWorkspace_DoesNotMarkOwnedByAnotherAccountRepoAsBindingError()
    {
        using var workspace = new TempWorkspace();
        var physicalRoot = workspace.Dir("physical");
        var repository = Path.Combine(physicalRoot, "CF100A_Demo_Impl");
        TestGit.InitRepo(repository);
        TestGit.Run(repository, "remote", "add", "origin",
            "https://gitea.example.test/RTCRepos/CF100A_Demo_Impl.git");

        var junctionRoot = workspace.PathFor("workspace-link");
        if (!TryCreateJunction(junctionRoot, physicalRoot))
            return;

        var config = new AppConfig
        {
            WorkspaceRoot = junctionRoot
        };
        using var snapshots = new SnapshotService(
            config,
            new LocalScanner(new DifferentOwnerGitCli(junctionRoot)));

        var snapshot = await snapshots.RefreshAsync();

        var component = Assert.Single(snapshot.Components);
        Assert.NotEqual("BINDING_ERROR", component.AggregateState);
        Assert.Equal("CF100A_Demo", component.ComponentId);
    }

    private sealed class DifferentOwnerGitCli(string trustedWorkspaceRoot) : GitCli(trustedWorkspaceRoot)
    {
        public override Task<GitResult> RunAsync(
            string workingDirectory,
            IReadOnlyList<string> arguments,
            CancellationToken cancellationToken = default,
            TimeSpan? timeout = null,
            IReadOnlyDictionary<string, string>? extraEnvironment = null)
        {
            var environment = extraEnvironment is null
                ? new Dictionary<string, string>()
                : new Dictionary<string, string>(extraEnvironment);
            environment["GIT_TEST_ASSUME_DIFFERENT_OWNER"] = "1";
            return base.RunAsync(workingDirectory, arguments, cancellationToken, timeout, environment);
        }
    }

    private static bool TryCreateJunction(string linkPath, string targetPath)
    {
        try
        {
            var startInfo = new ProcessStartInfo
            {
                FileName = "cmd.exe",
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            startInfo.ArgumentList.Add("/c");
            startInfo.ArgumentList.Add("mklink");
            startInfo.ArgumentList.Add("/J");
            startInfo.ArgumentList.Add(linkPath);
            startInfo.ArgumentList.Add(targetPath);

            using var process = Process.Start(startInfo);
            if (process is null)
                return false;
            process.StandardOutput.ReadToEnd();
            process.StandardError.ReadToEnd();
            process.WaitForExit();
            return process.ExitCode == 0 && Directory.Exists(linkPath);
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            return false;
        }
    }
}
