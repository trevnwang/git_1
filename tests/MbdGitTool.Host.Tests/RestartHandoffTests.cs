using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using MbdGitTool.Host.Services;

namespace MbdGitTool.Host.Tests;

[Collection("Restart process isolation")]
public sealed class RestartHandoffTests
{
    [Fact]
    public async Task Handoff_WaitsForStoppedBackendAndPersistedJobsBeforeAuthorizingShutdown()
    {
        var events = new List<string>();
        var preparationStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var allowPreparation = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task<bool>? shutdownGate = null;
        Func<CancellationToken, Task<Func<bool, CancellationToken, Task>?>> launch = _ =>
        {
            events.Add("child-ready");
            return Task.FromResult<Func<bool, CancellationToken, Task>?>((commit, _) =>
            {
                events.Add(commit ? "commit" : "abort");
                return Task.CompletedTask;
            });
        };
        async Task<bool> Prepare(CancellationToken cancellationToken)
        {
            events.Add("cancel-backend");
            preparationStarted.SetResult();
            await allowPreparation.Task.WaitAsync(cancellationToken);
            events.Add("persist-jobs");
            return true;
        }
        bool Schedule(Task<bool> authorization)
        {
            events.Add("schedule-shutdown");
            shutdownGate = authorization;
            return true;
        }

        var handoff = Handoff(launch, Prepare, () => events.Add("resume"), Schedule, TimeSpan.FromSeconds(5));
        await preparationStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Null(shutdownGate);
        allowPreparation.SetResult();

        Assert.True(await handoff);
        Assert.NotNull(shutdownGate);
        Assert.True(await shutdownGate!);
        Assert.Equal(new[] { "child-ready", "cancel-backend", "persist-jobs", "schedule-shutdown", "commit" }, events);
    }

    [Fact]
    public async Task Handoff_LaunchFailureLeavesBackendAndCurrentProcessAlone()
    {
        var prepared = false;
        var scheduled = false;
        var resumed = false;
        Func<CancellationToken, Task<Func<bool, CancellationToken, Task>?>> launch = _ =>
            Task.FromException<Func<bool, CancellationToken, Task>?>(new InvalidOperationException("launch failed"));

        var result = await Handoff(launch, _ => { prepared = true; return Task.FromResult(true); },
            () => resumed = true, _ => { scheduled = true; return true; }, TimeSpan.FromSeconds(2));

        Assert.False(result);
        Assert.False(prepared);
        Assert.False(scheduled);
        Assert.False(resumed);
    }

    [Fact]
    public async Task Handoff_PreparationFailureAbortsReplacementAndKeepsCurrentProcess()
    {
        var decisions = new List<bool>();
        var scheduled = false;
        var resumed = false;
        Func<CancellationToken, Task<Func<bool, CancellationToken, Task>?>> launch = _ =>
            Task.FromResult<Func<bool, CancellationToken, Task>?>((commit, _) =>
            {
                decisions.Add(commit);
                return Task.CompletedTask;
            });

        var result = await Handoff(launch, _ => Task.FromResult(false), () => resumed = true,
            _ => { scheduled = true; return true; }, TimeSpan.FromSeconds(2));

        Assert.False(result);
        Assert.Equal(new[] { false }, decisions);
        Assert.True(resumed);
        Assert.False(scheduled);
    }

    [Fact]
    public async Task Handoff_ReadinessTimeoutIsBoundedEvenIfLauncherIgnoresCancellation()
    {
        var neverReady = new TaskCompletionSource<Func<bool, CancellationToken, Task>?>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var prepared = false;
        var watch = Stopwatch.StartNew();

        var result = await Handoff(_ => neverReady.Task, _ => { prepared = true; return Task.FromResult(true); },
            () => { }, _ => true, TimeSpan.FromMilliseconds(100)).WaitAsync(TimeSpan.FromSeconds(3));

        Assert.False(result);
        Assert.False(prepared);
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(3));
    }

    [Fact]
    public async Task Handoff_CommitFailureWithoutChildHandleDoesNotResumeOrReleaseGate()
    {
        var resumed = false;
        var settled = false;
        Func<CancellationToken, Task<Func<bool, CancellationToken, Task>?>> launch = _ =>
            Task.FromResult<Func<bool, CancellationToken, Task>?>((commit, _) =>
                commit ? Task.FromException(new IOException("commit acknowledgement lost")) : Task.CompletedTask);

        var result = await RestartCoordinator.HandoffWithSettlementAsync(
            launch, _ => Task.FromResult(true), () => resumed = true, _ => true,
            () => settled = true, TimeSpan.FromSeconds(2), CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(3));

        Assert.False(result);
        Assert.False(resumed);
        Assert.False(settled);
    }

    [Fact]
    public async Task Handoff_LostCommitAckStopsExactChildBeforeASecondAttempt()
    {
        using var first = StartControlledProcess();
        using var unrelated = StartControlledProcess();
        var pipeName = "MbdGitTool-Restart-" + Guid.NewGuid().ToString("N");
        using var pipe = new NamedPipeServerStream(pipeName, PipeDirection.InOut, 1,
            PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        using var client = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
        await Task.WhenAll(pipe.WaitForConnectionAsync(), client.ConnectAsync()).WaitAsync(TimeSpan.FromSeconds(3));
        using var ownedFirst = Process.GetProcessById(first.Id);
        var signal = OwnedSignalOrCurrent(ownedFirst, pipe);
        var settled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var exitedWhenResumed = false;
        var handoff = RestartCoordinator.HandoffWithSettlementAsync(
            _ => Task.FromResult<Func<bool, CancellationToken, Task>?>(signal),
            _ => Task.FromResult(true),
            () => exitedWhenResumed = first.HasExited,
            _ => true,
            () => settled.TrySetResult(),
            TimeSpan.FromMilliseconds(200), CancellationToken.None);
        try
        {
            var message = new byte[1];
            await client.ReadExactlyAsync(message).AsTask().WaitAsync(TimeSpan.FromSeconds(3));
            Assert.Equal((byte)'C', message[0]);
            Assert.False(await handoff.WaitAsync(TimeSpan.FromSeconds(3)));
            await settled.Task.WaitAsync(TimeSpan.FromSeconds(3));
            Assert.True(first.HasExited);
            Assert.True(exitedWhenResumed);
            Assert.False(unrelated.HasExited);

            using var second = StartControlledProcess();
            try
            {
                var secondPipeName = "MbdGitTool-Restart-" + Guid.NewGuid().ToString("N");
                using var secondPipe = new NamedPipeServerStream(secondPipeName, PipeDirection.InOut, 1,
                    PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
                using var secondClient = new NamedPipeClientStream(".", secondPipeName, PipeDirection.InOut,
                    PipeOptions.Asynchronous);
                await Task.WhenAll(secondPipe.WaitForConnectionAsync(), secondClient.ConnectAsync())
                    .WaitAsync(TimeSpan.FromSeconds(3));
                using var ownedSecond = Process.GetProcessById(second.Id);
                var secondSignal = OwnedSignalOrCurrent(ownedSecond, secondPipe);
                var secondHandoff = RestartCoordinator.HandoffWithSettlementAsync(
                    _ => Task.FromResult<Func<bool, CancellationToken, Task>?>(secondSignal),
                    _ => Task.FromResult(true), () => { }, _ => true, () => { },
                    TimeSpan.FromSeconds(3), CancellationToken.None);
                await secondClient.ReadExactlyAsync(message).AsTask().WaitAsync(TimeSpan.FromSeconds(3));
                Assert.Equal((byte)'C', message[0]);
                await secondClient.WriteAsync(new byte[] { (byte)'W' });
                await secondClient.FlushAsync();
                Assert.True(await secondHandoff.WaitAsync(TimeSpan.FromSeconds(3)));
                Assert.True(first.HasExited);
                Assert.False(second.HasExited);
            }
            finally
            {
                if (!second.HasExited) second.Kill(entireProcessTree: true);
                await second.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(3));
            }
        }
        finally
        {
            if (!first.HasExited) first.Kill(entireProcessTree: true);
            if (!unrelated.HasExited) unrelated.Kill(entireProcessTree: true);
            await first.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(3));
            await unrelated.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(3));
        }
    }

    [Fact]
    public async Task Handoff_UnverifiableReplacementExitKeepsBackendAndRetryGateBlocked()
    {
        using var child = StartControlledProcess();
        var pipeName = "MbdGitTool-Restart-" + Guid.NewGuid().ToString("N");
        using var pipe = new NamedPipeServerStream(pipeName, PipeDirection.InOut, 1,
            PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        using var client = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
        await Task.WhenAll(pipe.WaitForConnectionAsync(), client.ConnectAsync()).WaitAsync(TimeSpan.FromSeconds(3));
        var unusableHandle = Process.GetProcessById(child.Id);
        var signal = OwnedSignalOrCurrent(unusableHandle, pipe);
        unusableHandle.Dispose();
        var settled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var resumed = false;
        try
        {
            var handoff = RestartCoordinator.HandoffWithSettlementAsync(
                _ => Task.FromResult<Func<bool, CancellationToken, Task>?>(signal),
                _ => Task.FromResult(true), () => resumed = true, _ => true,
                () => settled.TrySetResult(), TimeSpan.FromMilliseconds(200), CancellationToken.None);
            var message = new byte[1];
            await client.ReadExactlyAsync(message).AsTask().WaitAsync(TimeSpan.FromSeconds(3));
            Assert.Equal((byte)'C', message[0]);
            Assert.False(await handoff.WaitAsync(TimeSpan.FromSeconds(3)));
            Assert.False(resumed);
            Assert.False(settled.Task.IsCompleted);
            Assert.False(child.HasExited);
        }
        finally
        {
            if (!child.HasExited) child.Kill(entireProcessTree: true);
            await child.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(3));
        }
    }

    [Fact]
    public async Task Handoff_LateLauncherKeepsRetryBlockedUntilItsExactChildHasExited()
    {
        using var child = StartControlledProcess();
        using var unrelated = StartControlledProcess();
        using var pipe = new MemoryStream();
        using var ownedChild = Process.GetProcessById(child.Id);
        var lateLaunch = new TaskCompletionSource<Func<bool, CancellationToken, Task>?>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var settled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            var handoff = RestartCoordinator.HandoffWithSettlementAsync(
                _ => lateLaunch.Task, _ => Task.FromResult(true), () => { }, _ => true,
                () => settled.TrySetResult(), TimeSpan.FromMilliseconds(100), CancellationToken.None);
            Assert.False(await handoff.WaitAsync(TimeSpan.FromSeconds(3)));
            Assert.False(settled.Task.IsCompleted);
            lateLaunch.TrySetResult(OwnedSignalOrCurrent(ownedChild, pipe));
            await settled.Task.WaitAsync(TimeSpan.FromSeconds(3));
            Assert.True(child.HasExited);
            Assert.False(unrelated.HasExited);
        }
        finally
        {
            lateLaunch.TrySetResult(null);
            if (!child.HasExited) child.Kill(entireProcessTree: true);
            if (!unrelated.HasExited) unrelated.Kill(entireProcessTree: true);
            await child.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(3));
            await unrelated.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(3));
        }
    }

    [Fact]
    public async Task Handoff_DoesNotReleaseRestartGuardUntilTimedOutPreparationSettles()
    {
        var preparationStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finishPreparation = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var settled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var resumed = false;
        var method = typeof(RestartCoordinator).GetMethod("HandoffWithSettlementAsync", BindingFlags.Public | BindingFlags.Static);
        Assert.NotNull(method);
        var result = Assert.IsAssignableFrom<Task<bool>>(method!.Invoke(null, new object[]
        {
            (Func<CancellationToken, Task<Func<bool, CancellationToken, Task>?>>)(_ =>
                Task.FromResult<Func<bool, CancellationToken, Task>?>((_, _) => Task.CompletedTask)),
            (Func<CancellationToken, Task<bool>>)(async _ =>
            {
                preparationStarted.SetResult();
                await finishPreparation.Task;
                return true;
            }),
            (Action)(() => resumed = true),
            (Func<Task<bool>, bool>)(_ => true),
            (Action)(() => settled.SetResult()),
            TimeSpan.FromMilliseconds(100), CancellationToken.None
        }));
        await preparationStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.False(await result.WaitAsync(TimeSpan.FromSeconds(2)));
        Assert.False(settled.Task.IsCompleted);
        Assert.False(resumed);

        finishPreparation.SetResult();
        await settled.Task.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.True(resumed);
    }

    [Fact]
    public async Task Handoff_StuckWarmupDoesNotPreventRecoveryAfterServicesStop()
    {
        var warmup = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var servicesStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var settled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var resumed = 0;
        var drained = 0;
        var handoff = RestartCoordinator.HandoffWithSettlementAsync(
            _ => Task.FromResult<Func<bool, CancellationToken, Task>?>((_, _) => Task.CompletedTask),
            token => RestartCoordinator.PrepareForShutdownAsync(
                () => { }, warmup.Task,
                _ => { servicesStarted.SetResult(); return Task.FromResult(true); },
                _ => { Interlocked.Increment(ref drained); return Task.FromResult(true); },
                token),
            () => Interlocked.Increment(ref resumed),
            _ => true,
            () => settled.TrySetResult(),
            TimeSpan.FromMilliseconds(100), CancellationToken.None);
        try
        {
            await servicesStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));
            Assert.False(await handoff.WaitAsync(TimeSpan.FromSeconds(2)));
            await settled.Task.WaitAsync(TimeSpan.FromSeconds(2));
            Assert.Equal(1, Volatile.Read(ref resumed));
            Assert.Equal(0, Volatile.Read(ref drained));

            var later = await Handoff(
                _ => Task.FromResult<Func<bool, CancellationToken, Task>?>((_, _) => Task.CompletedTask),
                _ => Task.FromResult(true), () => { }, _ => true, TimeSpan.FromSeconds(2));
            Assert.True(later);
            warmup.SetResult();
            await Task.Delay(100);
            Assert.Equal(0, Volatile.Read(ref drained));
            Assert.Equal(1, Volatile.Read(ref resumed));
        }
        finally
        {
            warmup.TrySetResult();
            await settled.Task.WaitAsync(TimeSpan.FromSeconds(3));
        }
    }

    [Fact]
    public async Task Handoff_DoesNotDrainOrResumeUntilTimedOutServicesSettle()
    {
        var services = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var servicesStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var settled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var resumed = 0;
        var drained = 0;
        var handoff = RestartCoordinator.HandoffWithSettlementAsync(
            _ => Task.FromResult<Func<bool, CancellationToken, Task>?>((_, _) => Task.CompletedTask),
            token => RestartCoordinator.PrepareForShutdownAsync(
                () => { }, Task.CompletedTask,
                _ => { servicesStarted.SetResult(); return services.Task; },
                _ => { Interlocked.Increment(ref drained); return Task.FromResult(true); },
                token),
            () => Interlocked.Increment(ref resumed),
            _ => true,
            () => settled.TrySetResult(),
            TimeSpan.FromMilliseconds(100), CancellationToken.None);
        try
        {
            await servicesStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));
            Assert.False(await handoff.WaitAsync(TimeSpan.FromSeconds(2)));
            Assert.False(settled.Task.IsCompleted);
            Assert.Equal(0, Volatile.Read(ref resumed));

            services.SetResult(true);
            await settled.Task.WaitAsync(TimeSpan.FromSeconds(2));
            Assert.Equal(1, Volatile.Read(ref resumed));
            Assert.Equal(0, Volatile.Read(ref drained));
        }
        finally
        {
            services.TrySetResult(true);
            await settled.Task.WaitAsync(TimeSpan.FromSeconds(3));
        }
    }

    [Fact]
    public async Task Handoff_ShutdownSchedulingFailureAbortsReplacement()
    {
        var decisions = new List<bool>();
        var resumed = false;
        Func<CancellationToken, Task<Func<bool, CancellationToken, Task>?>> launch = _ =>
            Task.FromResult<Func<bool, CancellationToken, Task>?>((commit, _) =>
            {
                decisions.Add(commit);
                return Task.CompletedTask;
            });

        var result = await Handoff(launch, _ => Task.FromResult(true), () => resumed = true,
            _ => false, TimeSpan.FromSeconds(2));

        Assert.False(result);
        Assert.Equal(new[] { false }, decisions);
        Assert.True(resumed);
    }

    [Fact]
    public async Task ShutdownPreparation_WaitsForWarmupAndServicesBeforeDrainingGit()
    {
        var warmup = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var services = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var events = new List<string>();
        var method = typeof(RestartCoordinator).GetMethod("PrepareForShutdownAsync", BindingFlags.Public | BindingFlags.Static);
        Assert.NotNull(method);
        var task = Assert.IsAssignableFrom<Task<bool>>(method!.Invoke(null, new object[]
        {
            (Action)(() => events.Add("cancel-warmup")),
            warmup.Task,
            (Func<CancellationToken, Task<bool>>)(_ => { events.Add("stop-services"); return services.Task; }),
            (Func<CancellationToken, Task<bool>>)(_ => { events.Add("drain-git"); return Task.FromResult(true); }),
            CancellationToken.None
        }));

        services.SetResult(true);
        await Task.Delay(50);
        Assert.False(task.IsCompleted);
        Assert.Equal(new[] { "cancel-warmup", "stop-services" }, events);
        warmup.SetResult();
        Assert.True(await task.WaitAsync(TimeSpan.FromSeconds(2)));
        Assert.Equal(new[] { "cancel-warmup", "stop-services", "drain-git" }, events);
    }

    [Fact]
    public async Task Bootstrap_AuthorizesOrdinaryStartupButRejectsMalformedRestart()
    {
        using var sandbox = new InstanceGuardSandbox();
        var ordinary = await GuardedStartup(Array.Empty<string>(), sandbox.FilePath);
        var malformed = await GuardedStartup(new[] { "--restart-wait", "invalid" }, sandbox.FilePath);
        try
        {
            Assert.Equal(StartupDisposition.Ready, ordinary.Disposition);
            Assert.NotNull(ordinary.Lease);
            Assert.Equal(StartupDisposition.RestartFailed, malformed.Disposition);
            Assert.Null(malformed.Lease);
        }
        finally
        {
            ordinary.Lease?.Dispose();
            malformed.Lease?.Dispose();
        }
    }

    [Fact]
    public async Task Bootstrap_ManualStartCannotServeWhileOldProcessHoldsInstanceGuard()
    {
        using var sandbox = new InstanceGuardSandbox();
        using var oldProcess = await StartGuardHolderAsync(sandbox.FilePath);
        StartupAuthorization? startup = null;
        try
        {
            startup = await GuardedStartup(Array.Empty<string>(), sandbox.FilePath);
            Assert.Null(startup.Lease);
            Assert.Equal(StartupDisposition.AlreadyRunning, startup.Disposition);
            Assert.False(oldProcess.HasExited);
        }
        finally
        {
            startup?.Lease?.Dispose();
            await StopControlledProcessAsync(oldProcess);
        }
    }

    [Fact]
    public async Task Bootstrap_ReplacementHandshakesBeforeAcquiringGuardAndExcludesManualStartup()
    {
        using var sandbox = new InstanceGuardSandbox();
        using var oldProcess = await StartGuardHolderAsync(sandbox.FilePath);
        var pipeName = "MbdGitTool-Restart-" + Guid.NewGuid().ToString("N");
        using var pipe = new NamedPipeServerStream(pipeName, PipeDirection.InOut, 1,
            PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        StartupAuthorization? replacement = null;
        StartupAuthorization? manual = null;
        try
        {
            var args = new[] { "--restart-wait", oldProcess.Id.ToString(),
                oldProcess.StartTime.ToUniversalTime().Ticks.ToString(), pipeName };
            var opening = GuardedStartup(args, sandbox.FilePath);
            await pipe.WaitForConnectionAsync().WaitAsync(TimeSpan.FromSeconds(5));
            var message = new byte[1];
            await pipe.ReadExactlyAsync(message).AsTask().WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal((byte)'R', message[0]);
            await pipe.WriteAsync(new byte[] { (byte)'C' });
            await pipe.FlushAsync();
            await pipe.ReadExactlyAsync(message).AsTask().WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal((byte)'W', message[0]);
            Assert.False(opening.IsCompleted);

            await StopControlledProcessAsync(oldProcess);
            replacement = await opening.WaitAsync(TimeSpan.FromSeconds(8));
            Assert.Equal(StartupDisposition.Ready, replacement.Disposition);
            Assert.NotNull(replacement.Lease);
            manual = await GuardedStartup(Array.Empty<string>(), sandbox.FilePath);
            Assert.Null(manual.Lease);
            Assert.Equal(StartupDisposition.AlreadyRunning, manual.Disposition);
        }
        finally
        {
            manual?.Lease?.Dispose();
            replacement?.Lease?.Dispose();
            await StopControlledProcessAsync(oldProcess);
        }
    }

    [Fact]
    public async Task Bootstrap_UnavailableGuardDoesNotAuthorizeStartup()
    {
        using var sandbox = new InstanceGuardSandbox();
        var blocker = Path.Combine(sandbox.DirectoryPath, "not-a-directory");
        File.WriteAllText(blocker, "fixture");
        var startup = await GuardedStartup(Array.Empty<string>(), Path.Combine(blocker, "guard"));
        try
        {
            Assert.Null(startup.Lease);
            Assert.Equal(StartupDisposition.GuardUnavailable, startup.Disposition);
        }
        finally
        {
            startup.Lease?.Dispose();
        }
    }

    [Fact]
    public async Task Bootstrap_RelativeGuardPathFailsClosed()
    {
        using var sandbox = new InstanceGuardSandbox();
        var relativePath = Path.GetRelativePath(Environment.CurrentDirectory, sandbox.FilePath);
        Assert.False(Path.IsPathFullyQualified(relativePath));
        var startup = await GuardedStartup(Array.Empty<string>(), relativePath);
        try
        {
            Assert.Equal(StartupDisposition.GuardUnavailable, startup.Disposition);
            Assert.Null(startup.Lease);
            Assert.False(File.Exists(sandbox.FilePath));
        }
        finally
        {
            startup.Lease?.Dispose();
        }
    }

    [Fact]
    public async Task Bootstrap_SimultaneousManualStartsAdmitOnlyOneInstance()
    {
        using var sandbox = new InstanceGuardSandbox();
        var launches = Enumerable.Range(0, 8)
            .Select(_ => Task.Run(() => GuardedStartup(Array.Empty<string>(), sandbox.FilePath)))
            .ToArray();
        var results = await Task.WhenAll(launches).WaitAsync(TimeSpan.FromSeconds(8));
        try
        {
            Assert.Single(results, item => item.Lease is not null);
            Assert.All(results.Where(item => item.Lease is null),
                item => Assert.Equal(StartupDisposition.AlreadyRunning, item.Disposition));
        }
        finally
        {
            foreach (var result in results) result.Lease?.Dispose();
        }
    }

    [Fact]
    public async Task Bootstrap_CrashedInstanceReleasesGuardDespiteRemainingLockFile()
    {
        using var sandbox = new InstanceGuardSandbox();
        using var oldProcess = await StartGuardHolderAsync(sandbox.FilePath);
        StartupAuthorization? blocked = null;
        StartupAuthorization? recovered = null;
        StartupAuthorization? duplicate = null;
        try
        {
            blocked = await GuardedStartup(Array.Empty<string>(), sandbox.FilePath);
            Assert.Equal(StartupDisposition.AlreadyRunning, blocked.Disposition);
            Assert.Null(blocked.Lease);
            oldProcess.Kill(entireProcessTree: true);
            await oldProcess.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
            Assert.True(File.Exists(sandbox.FilePath));

            recovered = await GuardedStartup(Array.Empty<string>(), sandbox.FilePath);
            Assert.Equal(StartupDisposition.Ready, recovered.Disposition);
            Assert.NotNull(recovered.Lease);
            duplicate = await GuardedStartup(Array.Empty<string>(), sandbox.FilePath);
            Assert.Equal(StartupDisposition.AlreadyRunning, duplicate.Disposition);
            Assert.Null(duplicate.Lease);
        }
        finally
        {
            blocked?.Lease?.Dispose();
            recovered?.Lease?.Dispose();
            duplicate?.Lease?.Dispose();
            await StopControlledProcessAsync(oldProcess);
        }
    }

    [Fact]
    public async Task Bootstrap_HoldsGuardUntilAuthorizedInstanceReleasesIt()
    {
        using var sandbox = new InstanceGuardSandbox();
        var first = await GuardedStartup(Array.Empty<string>(), sandbox.FilePath);
        StartupAuthorization? second = null;
        StartupAuthorization? afterExit = null;
        try
        {
            Assert.Equal(StartupDisposition.Ready, first.Disposition);
            Assert.NotNull(first.Lease);
            second = await GuardedStartup(Array.Empty<string>(), sandbox.FilePath);
            Assert.Equal(StartupDisposition.AlreadyRunning, second.Disposition);
            Assert.Null(second.Lease);

            first.Lease.Dispose();
            afterExit = await GuardedStartup(Array.Empty<string>(), sandbox.FilePath);
            Assert.Equal(StartupDisposition.Ready, afterExit.Disposition);
            Assert.NotNull(afterExit.Lease);
        }
        finally
        {
            first.Lease?.Dispose();
            second?.Lease?.Dispose();
            afterExit?.Lease?.Dispose();
        }
    }

    [Fact]
    public async Task Bootstrap_ParentTimeoutDoesNotBypassTheGuardOrKillOldProcess()
    {
        using var sandbox = new InstanceGuardSandbox();
        using var oldProcess = await StartGuardHolderAsync(sandbox.FilePath);
        var pipeName = "MbdGitTool-Restart-" + Guid.NewGuid().ToString("N");
        using var pipe = new NamedPipeServerStream(pipeName, PipeDirection.InOut, 1,
            PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        StartupAuthorization? replacement = null;
        StartupAuthorization? manual = null;
        try
        {
            var args = new[] { "--restart-wait", oldProcess.Id.ToString(),
                oldProcess.StartTime.ToUniversalTime().Ticks.ToString(), pipeName };
            var opening = RestartBootstrap.AuthorizeWithInstanceGuardAsync(
                args, TimeSpan.FromSeconds(3), TimeSpan.FromSeconds(2), sandbox.FilePath, CancellationToken.None);
            await pipe.WaitForConnectionAsync().WaitAsync(TimeSpan.FromSeconds(5));
            var message = new byte[1];
            await pipe.ReadExactlyAsync(message).AsTask().WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal((byte)'R', message[0]);
            await pipe.WriteAsync(new byte[] { (byte)'C' });
            await pipe.FlushAsync();
            await pipe.ReadExactlyAsync(message).AsTask().WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal((byte)'W', message[0]);

            replacement = await opening.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(StartupDisposition.RestartFailed, replacement.Disposition);
            Assert.Null(replacement.Lease);
            Assert.False(oldProcess.HasExited);
            manual = await GuardedStartup(Array.Empty<string>(), sandbox.FilePath);
            Assert.Equal(StartupDisposition.AlreadyRunning, manual.Disposition);
            Assert.Null(manual.Lease);
        }
        finally
        {
            replacement?.Lease?.Dispose();
            manual?.Lease?.Dispose();
            await StopControlledProcessAsync(oldProcess);
        }
    }

    [Fact]
    public async Task Bootstrap_InvalidRestartDoesNotCreateOrAcquireInstanceGuard()
    {
        using var sandbox = new InstanceGuardSandbox();
        var startup = await GuardedStartup(new[] { "--restart-wait", "invalid" }, sandbox.FilePath);
        try
        {
            Assert.Equal(StartupDisposition.RestartFailed, startup.Disposition);
            Assert.Null(startup.Lease);
            Assert.False(File.Exists(sandbox.FilePath));
        }
        finally
        {
            startup.Lease?.Dispose();
        }
    }

    [Fact]
    public async Task Bootstrap_InvalidArgumentsNeverStartTheReplacement()
    {
        var invalid = await Bootstrap(new[] { "--restart-wait", "0", "0", "invalid" })
            .WaitAsync(TimeSpan.FromSeconds(2));
        Assert.False(invalid);
    }

    [Fact]
    public async Task Bootstrap_DoesNotServeUntilValidatedOldProcessExits()
    {
        var pipeName = "MbdGitTool-Restart-" + Guid.NewGuid().ToString("N");
        using var pipe = new NamedPipeServerStream(pipeName, PipeDirection.InOut, 1,
            PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        using var child = StartControlledProcess();
        try
        {
            var args = new[] { "--restart-wait", child.Id.ToString(),
                child.StartTime.ToUniversalTime().Ticks.ToString(), pipeName };
            var bootstrap = Bootstrap(args);
            await pipe.WaitForConnectionAsync().WaitAsync(TimeSpan.FromSeconds(3));
            var message = new byte[1];
            await pipe.ReadExactlyAsync(message).AsTask().WaitAsync(TimeSpan.FromSeconds(3));
            Assert.Equal((byte)'R', message[0]);
            await pipe.WriteAsync(new byte[] { (byte)'C' });
            await pipe.FlushAsync();
            await pipe.ReadExactlyAsync(message).AsTask().WaitAsync(TimeSpan.FromSeconds(3));
            Assert.Equal((byte)'W', message[0]);
            await Task.Delay(100);
            Assert.False(bootstrap.IsCompleted);

            await child.StandardInput.WriteLineAsync("done");
            Assert.True(await bootstrap.WaitAsync(TimeSpan.FromSeconds(6)));
        }
        finally
        {
            if (!child.HasExited) child.Kill(entireProcessTree: true);
        }
    }

    [Fact]
    public async Task CommitSignal_WaitsForReplacementAcknowledgementBeforeShutdown()
    {
        var method = typeof(RestartCoordinator).GetMethod("SendDecisionAsync", BindingFlags.Public | BindingFlags.Static);
        Assert.NotNull(method);
        var pipeName = "MbdGitTool-Restart-" + Guid.NewGuid().ToString("N");
        using var server = new NamedPipeServerStream(pipeName, PipeDirection.InOut, 1,
            PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        using var child = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
        await Task.WhenAll(server.WaitForConnectionAsync(), child.ConnectAsync()).WaitAsync(TimeSpan.FromSeconds(3));
        var send = Assert.IsAssignableFrom<Task>(method!.Invoke(null, new object[] { server, true, CancellationToken.None }));
        var message = new byte[1];
        await child.ReadExactlyAsync(message).AsTask().WaitAsync(TimeSpan.FromSeconds(3));
        Assert.Equal((byte)'C', message[0]);
        Assert.False(send.IsCompleted);
        await child.WriteAsync(new byte[] { (byte)'W' });
        await child.FlushAsync();
        await send.WaitAsync(TimeSpan.FromSeconds(3));
    }

    [Fact]
    public async Task ParentGuard_RejectsWrongIdentityAndWaitsForTheExactProcessToExit()
    {
        var type = typeof(AppConfig).Assembly.GetType("MbdGitTool.Host.Services.RestartParent");
        Assert.NotNull(type);
        var open = type!.GetMethod("TryOpen", BindingFlags.Public | BindingFlags.Static);
        Assert.NotNull(open);
        Assert.Null(open!.Invoke(null, new object[] { -1, 0L }));

        using var child = StartControlledProcess();
        try
        {
            var started = child.StartTime.ToUniversalTime().Ticks;
            Assert.Null(open.Invoke(null, new object[] { child.Id, started + TimeSpan.TicksPerSecond }));
            Assert.False(child.HasExited);
            using var parent = Assert.IsAssignableFrom<IDisposable>(open.Invoke(null, new object[] { child.Id, started }));
            var wait = parent.GetType().GetMethod("WaitAsync", BindingFlags.Public | BindingFlags.Instance);
            Assert.NotNull(wait);
            var timedOut = Assert.IsAssignableFrom<Task<bool>>(wait!.Invoke(parent, new object[] { TimeSpan.FromMilliseconds(100), CancellationToken.None }));
            Assert.False(await timedOut.WaitAsync(TimeSpan.FromSeconds(3)));
            Assert.False(child.HasExited);

            var completed = Assert.IsAssignableFrom<Task<bool>>(wait.Invoke(parent, new object[] { TimeSpan.FromSeconds(5), CancellationToken.None }));
            await child.StandardInput.WriteLineAsync("done");
            Assert.True(await completed.WaitAsync(TimeSpan.FromSeconds(6)));
        }
        finally
        {
            if (!child.HasExited) child.Kill(entireProcessTree: true);
        }
    }

    private static Process StartControlledProcess()
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = Environment.GetEnvironmentVariable("ComSpec")!,
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };
        startInfo.ArgumentList.Add("/d");
        startInfo.ArgumentList.Add("/q");
        startInfo.ArgumentList.Add("/c");
        startInfo.ArgumentList.Add("set /p MBD_TEST_WAIT=");
        return Process.Start(startInfo)!;
    }

    private static async Task<Process> StartGuardHolderAsync(string filePath)
    {
        var script = "$f=[IO.File]::Open('" + filePath.Replace("'", "''", StringComparison.Ordinal)
            + "',[IO.FileMode]::OpenOrCreate,[IO.FileAccess]::ReadWrite,[IO.FileShare]::None);"
            + "[Console]::WriteLine('ready');[Console]::In.ReadLine() | Out-Null";
        var startInfo = new ProcessStartInfo
        {
            FileName = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System),
                "WindowsPowerShell", "v1.0", "powershell.exe"),
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };
        startInfo.ArgumentList.Add("-NoProfile");
        startInfo.ArgumentList.Add("-NonInteractive");
        startInfo.ArgumentList.Add("-EncodedCommand");
        startInfo.ArgumentList.Add(Convert.ToBase64String(Encoding.Unicode.GetBytes(script)));
        var process = Process.Start(startInfo)!;
        try
        {
            Assert.Equal("ready", await process.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(8)));
            return process;
        }
        catch
        {
            await StopControlledProcessAsync(process);
            process.Dispose();
            throw;
        }
    }

    private static async Task StopControlledProcessAsync(Process process)
    {
        if (process.HasExited) return;
        try
        {
            await process.StandardInput.WriteLineAsync("done");
            await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
        }
        finally
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
                await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
            }
        }
    }

    private static Task<StartupAuthorization> GuardedStartup(string[] args, string filePath) =>
        RestartBootstrap.AuthorizeWithInstanceGuardAsync(
            args, TimeSpan.FromSeconds(3), TimeSpan.FromSeconds(5), filePath, CancellationToken.None);

    private sealed class InstanceGuardSandbox : IDisposable
    {
        public string DirectoryPath { get; } = Path.Combine(
            Path.GetTempPath(), "mbd-instance-guard-" + Guid.NewGuid().ToString("N"));
        public string FilePath => Path.Combine(DirectoryPath, "instance.lock");

        public InstanceGuardSandbox() => Directory.CreateDirectory(DirectoryPath);
        public void Dispose() => Directory.Delete(DirectoryPath, recursive: true);
    }

    private static Func<bool, CancellationToken, Task> OwnedSignalOrCurrent(Process child, Stream pipe)
    {
        var type = typeof(RestartCoordinator).Assembly.GetType("MbdGitTool.Host.Services.RestartReplacement");
        if (type is not null)
        {
            var replacement = Activator.CreateInstance(type, child, pipe);
            var method = type.GetMethod("SignalAsync", BindingFlags.Public | BindingFlags.Instance);
            Assert.NotNull(replacement);
            Assert.NotNull(method);
            return (Func<bool, CancellationToken, Task>)method!.CreateDelegate(
                typeof(Func<bool, CancellationToken, Task>), replacement);
        }

        var sent = 0;
        return (commit, cancellationToken) =>
            Interlocked.Exchange(ref sent, 1) == 0
                ? RestartCoordinator.SendDecisionAsync(pipe, commit, cancellationToken)
                : Task.CompletedTask;
    }

    [CollectionDefinition("Restart process isolation", DisableParallelization = true)]
    public sealed class RestartProcessIsolationCollection { }

    private static Task<bool> Bootstrap(string[] args)
    {
        var type = typeof(AppConfig).Assembly.GetType("MbdGitTool.Host.Services.RestartBootstrap");
        Assert.NotNull(type);
        var method = type!.GetMethod("WaitAsync", BindingFlags.Public | BindingFlags.Static);
        Assert.NotNull(method);
        return Assert.IsAssignableFrom<Task<bool>>(method!.Invoke(null, new object[]
        {
            args, TimeSpan.FromSeconds(3), TimeSpan.FromSeconds(5), CancellationToken.None
        }));
    }

    private static Task<bool> Handoff(
        Func<CancellationToken, Task<Func<bool, CancellationToken, Task>?>> launch,
        Func<CancellationToken, Task<bool>> prepare,
        Action resume,
        Func<Task<bool>, bool> schedule,
        TimeSpan timeout)
    {
        var type = typeof(AppConfig).Assembly.GetType("MbdGitTool.Host.Services.RestartCoordinator");
        Assert.NotNull(type);
        var method = type!.GetMethod("HandoffAsync", BindingFlags.Public | BindingFlags.Static);
        Assert.NotNull(method);
        return Assert.IsAssignableFrom<Task<bool>>(method!.Invoke(null, new object[]
        {
            launch, prepare, resume, schedule, timeout, CancellationToken.None
        }));
    }
}
