using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using MbdGitTool.Host.Services;

namespace MbdGitTool.Host.Tests;

[Collection("Restart process isolation")]
public sealed class WindowsJobProcessTests
{
    [Fact]
    public async Task IsolatedProcess_PreservesArgumentsAndRedirectedStreams()
    {
        var values = new[] { "plain", "with spaces", "quote\"and\\slashes\\", string.Empty };
        var script = """
            $all=[Environment]::GetCommandLineArgs();
            foreach($i in (($all.Length-4)..($all.Length-1))) {
                [Console]::Out.WriteLine('v:'+[Convert]::ToBase64String([Text.Encoding]::UTF8.GetBytes($all[$i])))
            }
            [Console]::Error.WriteLine('fixture-error'); #
            """.Replace("\r", " ").Replace("\n", " ");
        var startInfo = PowerShell();
        startInfo.ArgumentList.Add("-Command");
        startInfo.ArgumentList.Add(script);
        foreach (var value in values) startInfo.ArgumentList.Add(value);

        using var process = Start(startInfo);
        var output = GetReader(process, "StandardOutput");
        var error = GetReader(process, "StandardError");
        var outputTask = output.ReadToEndAsync();
        var errorTask = error.ReadToEndAsync();
        Assert.Equal(0, await WaitForRoot(process).WaitAsync(TimeSpan.FromSeconds(10)));
        var lines = (await outputTask).Replace("\r", "").Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(values.Length, lines.Length);
        for (var i = 0; i < values.Length; i++)
            Assert.Equal(values[i], Encoding.UTF8.GetString(Convert.FromBase64String(lines[i][2..])));
        Assert.Contains("fixture-error", await errorTask, StringComparison.Ordinal);
    }

    [Fact]
    public void IsolatedProcess_RejectsEmbeddedNullInEnvironmentBeforeStarting()
    {
        var startInfo = PowerShell();
        startInfo.ArgumentList.Add("-Command");
        startInfo.ArgumentList.Add("exit 0");
        startInfo.Environment["MBD_FIXTURE"] = "value\0MBD_INJECTED=1";
        IDisposable? started = null;
        try
        {
            var failure = Record.Exception(() => started = Start(startInfo));
            var invocation = Assert.IsType<TargetInvocationException>(failure);
            Assert.IsType<ArgumentException>(invocation.InnerException);
            Assert.Null(started);
        }
        finally
        {
            started?.Dispose();
        }
    }

    [Fact]
    public async Task RestartDrain_StopsDescendantsEvenAfterTheirGitRootExits_WithoutTouchingOtherProcesses()
    {
        var script = """
            $s=New-Object Diagnostics.ProcessStartInfo;
            $s.FileName=$env:ComSpec; $s.UseShellExecute=$false; $s.CreateNoWindow=$true;
            $s.Arguments='/d /q /c set /p MBD_TEST_WAIT=';
            $p=[Diagnostics.Process]::Start($s); [Console]::Out.WriteLine($p.Id)
            """;
        var startInfo = PowerShell();
        startInfo.RedirectStandardInput = true;
        startInfo.ArgumentList.Add("-EncodedCommand");
        startInfo.ArgumentList.Add(Convert.ToBase64String(Encoding.Unicode.GetBytes(script)));

        using var group = Start(startInfo);
        using var unrelated = StartUnrelatedProcess();
        Process? descendant = null;
        IDisposable? registration = null;
        try
        {
            var line = await GetReader(group, "StandardOutput").ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(10));
            Assert.True(int.TryParse(line, out var processId));
            descendant = Process.GetProcessById(processId);
            Assert.Equal(0, await WaitForRoot(group).WaitAsync(TimeSpan.FromSeconds(10)));
            Assert.False(descendant.HasExited);
            Assert.False(unrelated.HasExited);

            var track = typeof(GitProcessRegistry).GetMethod("TrackOwned",
                BindingFlags.NonPublic | BindingFlags.Static, null, new[] { group.GetType() }, null);
            Assert.NotNull(track);
            registration = Assert.IsAssignableFrom<IDisposable>(track!.Invoke(null, new object[] { group }));
            registration.Dispose();
            using (var deadline = new CancellationTokenSource(TimeSpan.FromMilliseconds(100)))
                Assert.False(await GitProcessRegistry.WaitForExitAsync(deadline.Token));

            var stop = typeof(GitProcessRegistry).GetMethod("StopAndWaitForExitAsync", BindingFlags.Public | BindingFlags.Static);
            Assert.NotNull(stop);
            var drained = Assert.IsAssignableFrom<Task<bool>>(stop!.Invoke(null, new object[] { CancellationToken.None }));
            Assert.True(await drained.WaitAsync(TimeSpan.FromSeconds(10)));
            await descendant.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
            Assert.False(unrelated.HasExited);
        }
        finally
        {
            registration?.Dispose();
            if (descendant is not null)
            {
                if (!descendant.HasExited)
                {
                    descendant.Kill(entireProcessTree: true);
                    await descendant.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
                }
                descendant.Dispose();
            }
            if (!unrelated.HasExited)
            {
                await unrelated.StandardInput.WriteLineAsync("done");
                await unrelated.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
            }
        }
    }

    [Fact]
    public async Task GitCli_RestartDrainOwnsDetachedDescendantsOfCompletedCommands()
    {
        var directory = Path.Combine(Environment.CurrentDirectory, "git-restart-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        var pidFile = Path.Combine(directory, "child-pid");
        var started = DateTime.UtcNow;
        Process? descendant = null;
        try
        {
            var globalConfig = Path.Combine(directory, "empty-global-config");
            File.WriteAllText(globalConfig, "");
            var windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
            var script = "[IO.File]::WriteAllText($env:MBD_TEST_PIDFILE,[string]$PID); Start-Sleep -Seconds 30";
            var encoded = Convert.ToBase64String(Encoding.Unicode.GetBytes(script));
            var environment = new Dictionary<string, string>
            {
                ["GIT_CONFIG_NOSYSTEM"] = "1",
                ["GIT_CONFIG_GLOBAL"] = globalConfig,
                ["HOME"] = directory,
                ["USERPROFILE"] = directory,
                ["MBD_GITEA_TOKEN"] = "fixture",
                ["MBD_TEST_PIDFILE"] = pidFile,
                ["PATH"] = Path.Combine(windows, "System32") + ";"
                    + Path.Combine(windows, "System32", "WindowsPowerShell", "v1.0")
            };
            var git = new GitCli();
            var result = await git.RunAsync(directory, new[]
            {
                "-c", $"alias.fixture-detach=!powershell.exe -NoLogo -NoProfile -NonInteractive -EncodedCommand {encoded} </dev/null >/dev/null 2>&1 &",
                "fixture-detach"
            }, extraEnvironment: environment);
            Assert.True(result.Success, result.Stderr);
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            int processId;
            while (!File.Exists(pidFile) || !int.TryParse(File.ReadAllText(pidFile), out processId))
                await Task.Delay(50, deadline.Token);
            descendant = Process.GetProcessById(processId);
            Assert.False(descendant.HasExited);

            Assert.True(await GitProcessRegistry.StopAndWaitForExitAsync(CancellationToken.None)
                .WaitAsync(TimeSpan.FromSeconds(10)));
            await descendant.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
        }
        finally
        {
            if (descendant is null && File.Exists(pidFile)
                && int.TryParse(File.ReadAllText(pidFile), out var processId))
            {
                try
                {
                    var candidate = Process.GetProcessById(processId);
                    if (candidate.StartTime.ToUniversalTime() >= started.AddSeconds(-1)
                        && string.Equals(candidate.ProcessName, "powershell", StringComparison.OrdinalIgnoreCase))
                        descendant = candidate;
                    else
                        candidate.Dispose();
                }
                catch (ArgumentException) { }
            }
            if (descendant is not null)
            {
                if (!descendant.HasExited)
                {
                    descendant.Kill(entireProcessTree: true);
                    await descendant.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
                }
                descendant.Dispose();
            }
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task CheckIgnore_RestartDrainOwnsDescendantsWithoutChangingResults()
    {
        var directory = Path.Combine(Environment.CurrentDirectory, "git-restart-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        Process? descendant = null;
        try
        {
            var pidFile = Path.Combine(directory, "child-pid");
            var executable = await BuildFakeGitAsync(directory, pidFile);
            var index = new GitStatusIndex(new GitCli { GitExecutable = executable });
            var ignored = await index.CheckIgnoredAsync(directory, new[] { "ignored.txt", "kept.txt" }, CancellationToken.None);
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            int processId;
            while (!File.Exists(pidFile) || !int.TryParse(File.ReadAllText(pidFile), out processId))
                await Task.Delay(50, deadline.Token);
            descendant = Process.GetProcessById(processId);
            Assert.Contains("ignored.txt", ignored);
            Assert.DoesNotContain("kept.txt", ignored);
            Assert.False(descendant.HasExited);

            Assert.True(await GitProcessRegistry.StopAndWaitForExitAsync(CancellationToken.None)
                .WaitAsync(TimeSpan.FromSeconds(10)));
            await descendant.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
        }
        finally
        {
            if (descendant is not null)
            {
                if (!descendant.HasExited)
                {
                    descendant.Kill(entireProcessTree: true);
                    await descendant.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
                }
                descendant.Dispose();
            }
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task CheckIgnore_CancellationStopsGitBlockedWhileWritingInput()
    {
        var directory = Path.Combine(Environment.CurrentDirectory, "git-restart-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        Process? gitProcess = null;
        Task<IReadOnlySet<string>>? request = null;
        try
        {
            var pidFile = Path.Combine(directory, "child-pid");
            var executable = await BuildFakeGitAsync(directory, pidFile, stallBeforeRead: true);
            var index = new GitStatusIndex(new GitCli { GitExecutable = executable });
            var paths = Enumerable.Range(0, 12000).Select(i => $"{i:D6}-{new string('x', 160)}").ToArray();
            using var cancellation = new CancellationTokenSource();
            request = index.CheckIgnoredAsync(directory, paths, cancellation.Token);

            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            int processId;
            while (!File.Exists(pidFile) || !int.TryParse(File.ReadAllText(pidFile), out processId))
                await Task.Delay(25, deadline.Token);
            gitProcess = Process.GetProcessById(processId);
            await Task.Delay(100);
            cancellation.Cancel();

            Assert.Empty(await request.WaitAsync(TimeSpan.FromSeconds(2)));
            await gitProcess.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(2));
        }
        finally
        {
            if (gitProcess is not null)
            {
                if (!gitProcess.HasExited)
                {
                    gitProcess.Kill(entireProcessTree: true);
                    await gitProcess.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
                }
                gitProcess.Dispose();
            }
            if (request is not null)
                await request.WaitAsync(TimeSpan.FromSeconds(5));
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task CheckIgnore_LargeBidirectionalOutputDoesNotDeadlock()
    {
        var directory = Path.Combine(Environment.CurrentDirectory, "git-restart-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        Task<IReadOnlySet<string>>? request = null;
        using var cancellation = new CancellationTokenSource();
        try
        {
            var executable = await BuildFakeGitAsync(directory, Path.Combine(directory, "unused"), echoInput: true);
            var index = new GitStatusIndex(new GitCli { GitExecutable = executable });
            var paths = Enumerable.Range(0, 10000).Select(i => $"{i:D6}-{new string('x', 96)}").ToArray();
            request = index.CheckIgnoredAsync(directory, paths, cancellation.Token);

            var ignored = await request.WaitAsync(TimeSpan.FromSeconds(4));
            Assert.Equal(paths.Length, ignored.Count);
            Assert.Contains(paths[0], ignored);
            Assert.Contains(paths[^1], ignored);
        }
        finally
        {
            cancellation.Cancel();
            if (request is not null)
                await request.WaitAsync(TimeSpan.FromSeconds(5));
            Directory.Delete(directory, recursive: true);
        }
    }

    private static async Task<string> BuildFakeGitAsync(string directory, string pidFile,
        bool stallBeforeRead = false, bool echoInput = false)
    {
        var source = """
            using System;
            using System.Diagnostics;
            using System.IO;
            using System.Reflection;
            using System.Runtime.InteropServices;
            using System.Text;
            using System.Threading;
            static class Program
            {
                [StructLayout(LayoutKind.Sequential, CharSet=CharSet.Unicode)]
                struct Startup
                {
                    public int Size;
                    public IntPtr Reserved, Desktop, Title;
                    public int X, Y, XSize, YSize, XCount, YCount, Fill, Flags;
                    public short Show, ReservedSize;
                    public IntPtr ReservedData, Input, Output, Error;
                }
                [StructLayout(LayoutKind.Sequential)]
                struct ProcessInfo { public IntPtr Process, Thread; public uint Id, ThreadId; }
                [DllImport("kernel32.dll", EntryPoint="CreateProcessW", SetLastError=true, CharSet=CharSet.Unicode)]
                static extern bool CreateProcess(string application, StringBuilder command, IntPtr a, IntPtr b,
                    bool inherit, uint flags, IntPtr environment, string directory, ref Startup startup, out ProcessInfo process);
                [DllImport("kernel32.dll")] static extern bool CloseHandle(IntPtr handle);
                static void Main(string[] args)
                {
                    if (FIXTURE_STALL)
                    {
                        File.WriteAllText(@"PID_FILE", Process.GetCurrentProcess().Id.ToString());
                        Thread.Sleep(30000);
                        return;
                    }
                    if (FIXTURE_ECHO)
                    {
                        var buffer = new char[512];
                        int count;
                        while ((count = Console.In.Read(buffer, 0, buffer.Length)) > 0)
                        {
                            Console.Out.Write(buffer, 0, count);
                            Console.Out.Flush();
                        }
                        return;
                    }
                    if (args.Length != 0 && args[0] == "--fixture-child")
                    {
                        File.WriteAllText(@"PID_FILE", Process.GetCurrentProcess().Id.ToString());
                        Thread.Sleep(30000);
                        return;
                    }
                    var input = Console.In.ReadToEnd();
                    var exe = Assembly.GetExecutingAssembly().Location;
                    var startup = new Startup { Size = Marshal.SizeOf(typeof(Startup)) };
                    ProcessInfo child;
                    if (!CreateProcess(exe, new StringBuilder("\"" + exe + "\" --fixture-child"), IntPtr.Zero,
                        IntPtr.Zero, false, 0x08000000, IntPtr.Zero, null, ref startup, out child))
                        throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
                    CloseHandle(child.Process);
                    CloseHandle(child.Thread);
                    Console.Write(input.Split('\0')[0]);
                    Console.Write('\0');
                }
            }
            """.Replace("PID_FILE", pidFile.Replace("\"", "\"\""))
                .Replace("FIXTURE_STALL", stallBeforeRead ? "true" : "false")
                .Replace("FIXTURE_ECHO", echoInput ? "true" : "false");
        var sourcePath = Path.Combine(directory, "fake-git.cs");
        var executable = Path.Combine(directory, "fake-git.exe");
        File.WriteAllText(sourcePath, source);
        var windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        var compiler = new ProcessStartInfo(Path.Combine(windows, "Microsoft.NET", "Framework64", "v4.0.30319", "csc.exe"))
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            WorkingDirectory = directory
        };
        compiler.Environment.Clear();
        compiler.Environment["SystemRoot"] = windows;
        compiler.Environment["TEMP"] = directory;
        compiler.Environment["TMP"] = directory;
        compiler.ArgumentList.Add("/nologo");
        compiler.ArgumentList.Add("/out:" + executable);
        compiler.ArgumentList.Add(sourcePath);
        using var process = Process.Start(compiler)!;
        var output = process.StandardOutput.ReadToEndAsync();
        var error = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(20));
        Assert.True(process.ExitCode == 0, (await output) + (await error));
        return executable;
    }

    private static ProcessStartInfo PowerShell()
    {
        var windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        var info = new ProcessStartInfo(Path.Combine(windows, "System32", "WindowsPowerShell", "v1.0", "powershell.exe"))
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        info.Environment.Clear();
        info.Environment["SystemRoot"] = windows;
        info.Environment["WINDIR"] = windows;
        info.Environment["ComSpec"] = Path.Combine(windows, "System32", "cmd.exe");
        info.Environment["USERPROFILE"] = Environment.CurrentDirectory;
        info.Environment["TEMP"] = Environment.CurrentDirectory;
        info.Environment["TMP"] = Environment.CurrentDirectory;
        info.ArgumentList.Add("-NoLogo");
        info.ArgumentList.Add("-NoProfile");
        info.ArgumentList.Add("-NonInteractive");
        return info;
    }

    private static Process StartUnrelatedProcess()
    {
        var startInfo = new ProcessStartInfo(Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.Windows), "System32", "cmd.exe"))
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        startInfo.Environment.Clear();
        startInfo.Environment["SystemRoot"] = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        startInfo.ArgumentList.Add("/d");
        startInfo.ArgumentList.Add("/q");
        startInfo.ArgumentList.Add("/c");
        startInfo.ArgumentList.Add("set /p MBD_TEST_WAIT=");
        return Process.Start(startInfo)!;
    }

    private static IDisposable Start(ProcessStartInfo startInfo)
    {
        var type = typeof(AppConfig).Assembly.GetType("MbdGitTool.Host.Services.WindowsJobProcess");
        Assert.NotNull(type);
        var start = type!.GetMethod("Start", BindingFlags.Public | BindingFlags.Static);
        Assert.NotNull(start);
        return Assert.IsAssignableFrom<IDisposable>(start!.Invoke(null, new object[] { startInfo }));
    }

    private static StreamReader GetReader(IDisposable process, string name) =>
        Assert.IsType<StreamReader>(process.GetType().GetProperty(name)!.GetValue(process));

    private static Task<int> WaitForRoot(IDisposable process) =>
        Assert.IsAssignableFrom<Task<int>>(process.GetType().GetMethod("WaitForExitAsync")!
            .Invoke(process, new object[] { CancellationToken.None }));
}
