using System;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using MbdGitTool.Host.Bridge;
using MbdGitTool.Host.Services;

namespace MbdGitTool.Host.Tests;

public sealed class StartupRetentionRestartTests
{
    private const string ChildFlag = "MBD_TEST_RETENTION_RESTART_CHILD";
    private const string FixtureRoot = "MBD_TEST_RETENTION_RESTART_ROOT";

    [Fact]
    public async Task ChangedSave_DrainsStartupRetentionAndOwnedGitBeforeRestart()
    {
        if (Environment.GetEnvironmentVariable(ChildFlag) == "1")
        {
            await RunScenarioAsync();
            return;
        }

        var root = Path.Combine(Environment.CurrentDirectory, "retention-restart-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var fakeGit = await BuildFakeGitAsync(root);
            var startInfo = new ProcessStartInfo("dotnet")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                WorkingDirectory = Environment.CurrentDirectory
            };
            startInfo.Environment[ChildFlag] = "1";
            startInfo.Environment[FixtureRoot] = root;
            startInfo.Environment["PATH"] = Path.GetDirectoryName(fakeGit) + Path.PathSeparator
                + Environment.GetEnvironmentVariable("PATH");
            startInfo.Environment["TEMP"] = root;
            startInfo.Environment["TMP"] = root;
            startInfo.ArgumentList.Add("vstest");
            startInfo.ArgumentList.Add(typeof(StartupRetentionRestartTests).Assembly.Location);
            startInfo.ArgumentList.Add("/TestCaseFilter:FullyQualifiedName="
                + typeof(StartupRetentionRestartTests).FullName + "." + nameof(ChangedSave_DrainsStartupRetentionAndOwnedGitBeforeRestart));
            startInfo.ArgumentList.Add("/Logger:console;verbosity=minimal");
            using var child = Process.Start(startInfo)!;
            var stdout = child.StandardOutput.ReadToEndAsync();
            var stderr = child.StandardError.ReadToEndAsync();
            try
            {
                await child.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(45));
                Assert.True(child.ExitCode == 0, (await stdout) + (await stderr));
                Assert.True(File.Exists(Path.Combine(root, "scenario-passed")), (await stdout) + (await stderr));
            }
            finally
            {
                if (!child.HasExited)
                {
                    child.Kill(entireProcessTree: true);
                    await child.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
                }
            }
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    private static async Task RunScenarioAsync()
    {
        var root = Environment.GetEnvironmentVariable(FixtureRoot)!;
        var workspace = Path.Combine(root, "workspace");
        var replacementWorkspace = Path.Combine(root, "replacement");
        Directory.CreateDirectory(Path.Combine(workspace, "fixture-repo", ".git"));
        Directory.CreateDirectory(replacementWorkspace);
        File.WriteAllText(Path.Combine(root, "no-database"), "fixture");
        var config = new AppConfig
        {
            WorkspaceRoot = workspace,
            AuditRoot = Path.Combine(root, "audit"),
            JobsRoot = Path.Combine(root, "jobs"),
            JournalRoot = Path.Combine(root, "journal"),
            DatabasePath = Path.Combine(root, "no-database", "test.db"),
            ExportsRoot = Path.Combine(root, "exports")
        };
        var editor = new ConfigEditService(config, Path.Combine(root, "config.json"),
            environment: _ => null, tokenReader: () => null);
        using var snapshots = new SnapshotService(config);
        HostCommandRouter? router = null;
        Process? git = null;
        Process? descendant = null;
        var restartCalls = 0;
        var retentionFinishedBeforeRestart = false;
        var gitExitedBeforeRestart = false;
        var descendantExitedBeforeRestart = false;
        router = new HostCommandRouter(config, snapshots, configEditor: editor, restart: async token =>
        {
            restartCalls++;
            var ready = await router!.PrepareForRestartAsync(token);
            if (ready)
            {
                retentionFinishedBeforeRestart = router.StartupRetention.IsCompleted;
                gitExitedBeforeRestart = git!.HasExited;
                descendantExitedBeforeRestart = descendant!.HasExited;
            }
            return ready;
        });
        try
        {
            await router.StartupReconcile.WaitAsync(TimeSpan.FromSeconds(10));
            var gitPid = Path.Combine(root, "git-pid");
            var childPid = Path.Combine(root, "git-child-pid");
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            int gitId;
            int childId;
            while (!TryReadPid(gitPid, out gitId) || !TryReadPid(childPid, out childId))
                await Task.Delay(25, timeout.Token);

            git = Process.GetProcessById(gitId);
            descendant = Process.GetProcessById(childId);
            Assert.False(git.HasExited);
            Assert.False(descendant.HasExited);
            Assert.False(router.StartupRetention.IsCompleted);

            var journal = new OperationJournal(config);
            var target = journal.ReadAll().Last(entry => entry.Action == RetentionService.CleanupAction
                && entry.Status == OperationJournal.StatusStarted);
            var save = await router.DispatchAsync("saveConfig",
                JsonSerializer.SerializeToElement(new { workspaceRoot = replacementWorkspace }), CancellationToken.None)
                .WaitAsync(TimeSpan.FromSeconds(15));

            Assert.True(save.Ok, save.Error?.Message);
            Assert.Equal(1, restartCalls);
            Assert.True(retentionFinishedBeforeRestart);
            Assert.True(gitExitedBeforeRestart);
            Assert.True(descendantExitedBeforeRestart);
            Assert.Contains(journal.ReadAll(), entry =>
                entry.Id == target.Id && entry.Status == OperationJournal.StatusStarted);
            File.WriteAllText(Path.Combine(root, "scenario-passed"), "ok");
        }
        finally
        {
            router.Dispose();
            git ??= OpenFixtureProcess(root, "git-pid");
            descendant ??= OpenFixtureProcess(root, "git-child-pid");
            foreach (var process in new[] { git, descendant })
            {
                if (process is null) continue;
                if (!process.HasExited)
                {
                    process.Kill(entireProcessTree: true);
                    await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
                }
                process.Dispose();
            }
            await router.StartupRetention.WaitAsync(TimeSpan.FromSeconds(5));
        }
    }

    private static Process? OpenFixtureProcess(string root, string pidFile)
    {
        try
        {
            if (!TryReadPid(Path.Combine(root, pidFile), out var pid))
                return null;
            var process = Process.GetProcessById(pid);
            if (string.Equals(process.MainModule?.FileName, Path.Combine(root, "fake-git", "git.exe"),
                    StringComparison.OrdinalIgnoreCase))
                return process;
            process.Dispose();
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or Win32Exception or IOException)
        {
        }
        return null;
    }

    private static bool TryReadPid(string path, out int pid)
    {
        pid = 0;
        try { return File.Exists(path) && int.TryParse(File.ReadAllText(path), out pid) && pid > 0; }
        catch (IOException) { return false; }
    }

    private static async Task<string> BuildFakeGitAsync(string root)
    {
        const string source = """
            using System;
            using System.Diagnostics;
            using System.IO;
            using System.Reflection;
            using System.Threading;
            static class Program
            {
                static void Main(string[] args)
                {
                    string root = Environment.GetEnvironmentVariable("MBD_TEST_RETENTION_RESTART_ROOT");
                    if (args.Length != 0 && args[0] == "--fixture-child")
                    {
                        File.WriteAllText(Path.Combine(root, "git-child-pid"), Process.GetCurrentProcess().Id.ToString());
                        Thread.Sleep(30000);
                        return;
                    }
                    var child = new ProcessStartInfo(Assembly.GetExecutingAssembly().Location, "--fixture-child");
                    child.UseShellExecute = false;
                    child.CreateNoWindow = true;
                    Process.Start(child);
                    for (int i = 0; i != 200 && !File.Exists(Path.Combine(root, "git-child-pid")); i++)
                        Thread.Sleep(25);
                    File.WriteAllText(Path.Combine(root, "git-pid"), Process.GetCurrentProcess().Id.ToString());
                    Thread.Sleep(30000);
                }
            }
            """;
        var directory = Path.Combine(root, "fake-git");
        Directory.CreateDirectory(directory);
        var sourcePath = Path.Combine(directory, "fixture.cs");
        var executable = Path.Combine(directory, "git.exe");
        File.WriteAllText(sourcePath, source);
        var windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        var compiler = new ProcessStartInfo(Path.Combine(windows, "Microsoft.NET", "Framework64", "v4.0.30319", "csc.exe"))
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            WorkingDirectory = root
        };
        compiler.Environment["TEMP"] = root;
        compiler.Environment["TMP"] = root;
        compiler.ArgumentList.Add("/nologo");
        compiler.ArgumentList.Add("/out:" + executable);
        compiler.ArgumentList.Add(sourcePath);
        using var process = Process.Start(compiler)!;
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(20));
        Assert.True(process.ExitCode == 0, (await stdout) + (await stderr));
        return executable;
    }
}
