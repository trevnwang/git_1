using System;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.IO.Pipes;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32.SafeHandles;

namespace MbdGitTool.Host.Services;

/// <summary>Coordinates a replacement that is ready to wait, without stopping the current host on launch failure.</summary>
public static class RestartCoordinator
{
    public static Task<bool> HandoffAsync(
        Func<CancellationToken, Task<Func<bool, CancellationToken, Task>?>> launchReady,
        Func<CancellationToken, Task<bool>> prepare,
        Action resume,
        Func<Task<bool>, bool> scheduleShutdown,
        TimeSpan timeout,
        CancellationToken cancellationToken) =>
        HandoffWithSettlementAsync(launchReady, prepare, resume, scheduleShutdown, () => { }, timeout, cancellationToken);

    public static async Task<bool> HandoffWithSettlementAsync(
        Func<CancellationToken, Task<Func<bool, CancellationToken, Task>?>> launchReady,
        Func<CancellationToken, Task<bool>> prepare,
        Action resume,
        Func<Task<bool>, bool> scheduleShutdown,
        Action failureSettled,
        TimeSpan timeout,
        CancellationToken cancellationToken)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(timeout);
        var shutdownGate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        Func<bool, CancellationToken, Task>? signal = null;
        Task<Func<bool, CancellationToken, Task>?>? launching = null;
        Task<bool>? preparation = null;
        var succeeded = false;
        var commitAttempted = false;
        try
        {
            launching = Task.Run(() => launchReady(deadline.Token), CancellationToken.None);
            signal = await launching.WaitAsync(deadline.Token).ConfigureAwait(false);
            if (signal is null) return false;

            preparation = Task.Run(() => prepare(deadline.Token), CancellationToken.None);
            if (!await preparation.WaitAsync(deadline.Token).ConfigureAwait(false)) return false;
            if (!scheduleShutdown(shutdownGate.Task)) return false;

            commitAttempted = true;
            await signal(true, deadline.Token).WaitAsync(deadline.Token).ConfigureAwait(false);
            shutdownGate.TrySetResult(true);
            succeeded = true;
            return true;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return false;
        }
        finally
        {
            if (succeeded)
            {
                try { (signal?.Target as RestartReplacement)?.Dispose(); }
                catch (Exception ex) when (ex is not OutOfMemoryException) { }
            }
            else
            {
                shutdownGate.TrySetResult(false);
                var settlement = Task.Run(
                    () => SettleFailureAsync(launching, signal, preparation, resume, failureSettled, commitAttempted),
                    CancellationToken.None);
                try { await settlement.WaitAsync(TimeSpan.FromMilliseconds(500)).ConfigureAwait(false); }
                catch (Exception ex) when (ex is not OutOfMemoryException) { }
            }
        }
    }

    public static Task<bool> StartAsync(
        Func<CancellationToken, Task<bool>> prepare,
        Action resume,
        Func<Task<bool>, bool> scheduleShutdown,
        Action failureSettled,
        CancellationToken cancellationToken)
    {
        return HandoffWithSettlementAsync(
            LaunchReadyAsync,
            prepare,
            resume,
            scheduleShutdown,
            failureSettled,
            TimeSpan.FromSeconds(25),
            cancellationToken);
    }

    public static async Task<bool> PrepareForShutdownAsync(
        Action cancelWarmup,
        Task warmup,
        Func<CancellationToken, Task<bool>> prepareServices,
        Func<CancellationToken, Task<bool>> drainProcesses,
        CancellationToken cancellationToken)
    {
        Task<bool>? services = null;
        try
        {
            cancelWarmup();
            services = prepareServices(cancellationToken);
            await Task.WhenAll(warmup, services).WaitAsync(cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            return await services.ConfigureAwait(false)
                && await drainProcesses(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            if (services is not null)
            {
                try { await services.ConfigureAwait(false); }
                catch (Exception failure) when (failure is not OutOfMemoryException) { }
            }
            return false;
        }
    }

    private static async Task<Func<bool, CancellationToken, Task>?> LaunchReadyAsync(CancellationToken cancellationToken)
    {
        var executable = Environment.ProcessPath;
        if (string.IsNullOrWhiteSpace(executable)) return null;

        using var current = Process.GetCurrentProcess();
        var pipeName = RestartBootstrap.PipePrefix + Guid.NewGuid().ToString("N");
        var startInfo = new ProcessStartInfo(executable)
        {
            UseShellExecute = false,
            WorkingDirectory = AppContext.BaseDirectory
        };
        if (string.Equals(Path.GetFileNameWithoutExtension(executable), "dotnet", StringComparison.OrdinalIgnoreCase))
        {
            var entry = Assembly.GetEntryAssembly()?.Location;
            if (string.IsNullOrWhiteSpace(entry)) return null;
            startInfo.ArgumentList.Add(entry);
        }
        startInfo.ArgumentList.Add(RestartBootstrap.Argument);
        startInfo.ArgumentList.Add(current.Id.ToString(CultureInfo.InvariantCulture));
        startInfo.ArgumentList.Add(current.StartTime.ToUniversalTime().Ticks.ToString(CultureInfo.InvariantCulture));
        startInfo.ArgumentList.Add(pipeName);

        var pipe = new NamedPipeServerStream(pipeName, PipeDirection.InOut, 1, PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        Process? process = null;
        RestartReplacement? replacement = null;
        try
        {
            process = Process.Start(startInfo);
            if (process is null)
            {
                pipe.Dispose();
                return null;
            }
            replacement = new RestartReplacement(process, pipe);
            await pipe.WaitForConnectionAsync(cancellationToken).ConfigureAwait(false);
            var message = new byte[1];
            if (await pipe.ReadAsync(message, cancellationToken).ConfigureAwait(false) != 1 || message[0] != (byte)'R')
                throw new IOException("Replacement did not report readiness.");
            return replacement.SignalAsync;
        }
        catch
        {
            if (replacement is null && process is not null)
                replacement = new RestartReplacement(process, pipe);
            if (replacement is not null)
            {
                if (!await replacement.StopAndConfirmExitAsync().ConfigureAwait(false))
                    await Task.Delay(Timeout.InfiniteTimeSpan).ConfigureAwait(false);
                replacement.Dispose();
            }
            else pipe.Dispose();
            throw;
        }
    }

    public static async Task SendDecisionAsync(Stream pipe, bool commit, CancellationToken cancellationToken)
    {
        await pipe.WriteAsync(new[] { commit ? (byte)'C' : (byte)'A' }, cancellationToken).ConfigureAwait(false);
        await pipe.FlushAsync(cancellationToken).ConfigureAwait(false);
        if (!commit) return;
        var acknowledgement = new byte[1];
        if (await pipe.ReadAsync(acknowledgement, cancellationToken).ConfigureAwait(false) != 1
            || acknowledgement[0] != (byte)'W')
            throw new IOException("Replacement did not acknowledge the restart.");
    }

    private static async Task SettleFailureAsync(
        Task<Func<bool, CancellationToken, Task>?>? launching,
        Func<bool, CancellationToken, Task>? signal,
        Task<bool>? preparation,
        Action resume,
        Action failureSettled,
        bool commitAttempted)
    {
        if (signal is null && launching is not null)
        {
            try { signal = await launching.ConfigureAwait(false); }
            catch (Exception ex) when (ex is not OutOfMemoryException) { }
        }

        if (signal is not null)
        {
            try
            {
                using var abortDeadline = new CancellationTokenSource(TimeSpan.FromSeconds(1));
                await Task.Run(() => signal(false, abortDeadline.Token), CancellationToken.None)
                    .WaitAsync(abortDeadline.Token).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException) { }

            if (signal.Target is RestartReplacement replacement)
            {
                if (!await replacement.StopAndConfirmExitAsync().ConfigureAwait(false))
                    return;
                replacement.Dispose();
            }
            else if (commitAttempted)
            {
                HostLog.Warn("重启授权后缺少可验证的新进程句柄；继续阻断旧服务和后续重启");
                return;
            }
        }

        if (preparation is not null)
        {
            try { await preparation.ConfigureAwait(false); }
            catch (Exception ex) when (ex is not OutOfMemoryException) { }
            ResumeAndSettle(resume, failureSettled);
        }
        else SafeInvoke(failureSettled);
    }

    private static void ResumeAndSettle(Action resume, Action failureSettled)
    {
        SafeInvoke(resume);
        SafeInvoke(failureSettled);
    }

    private static void SafeInvoke(Action action)
    {
        try { action(); }
        catch (Exception ex) when (ex is not OutOfMemoryException) { }
    }
}

internal sealed class RestartReplacement : IDisposable
{
    private readonly Process _process;
    private readonly Stream _pipe;
    private readonly SafeProcessHandle? _processHandle;
    private int _signaled;

    public RestartReplacement(Process process, Stream pipe)
    {
        _process = process;
        _pipe = pipe;
        try { _processHandle = process.SafeHandle; }
        catch (Exception ex) when (ex is not OutOfMemoryException) { }
    }

    public async Task SignalAsync(bool commit, CancellationToken cancellationToken)
    {
        if (Interlocked.Exchange(ref _signaled, 1) != 0) return;
        await RestartCoordinator.SendDecisionAsync(_pipe, commit, cancellationToken).ConfigureAwait(false);
    }

    public async Task<bool> StopAndConfirmExitAsync()
    {
        try
        {
            _pipe.Dispose();
            if (_processHandle is null || _processHandle.IsInvalid || _processHandle.IsClosed)
                throw new InvalidOperationException("The replacement process handle is unavailable.");
            if (!_process.HasExited && !TerminateProcess(_processHandle, 1))
                HostLog.Warn("重启失败：无法终止替代进程，等待确认其退出；重启门禁保持关闭");
            await _process.WaitForExitAsync().ConfigureAwait(false);
            return _process.HasExited;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            HostLog.Warn($"重启失败：无法确认替代进程已退出（{ex.GetType().Name}），重启门禁保持关闭");
            return false;
        }
    }

    public void Dispose()
    {
        _pipe.Dispose();
        _process.Dispose();
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool TerminateProcess(SafeProcessHandle process, uint exitCode);
}

/// <summary>Holds the exact old process handle; it never terminates a process selected by PID.</summary>
public sealed class RestartParent : IDisposable
{
    private readonly Process _process;

    private RestartParent(Process process) => _process = process;

    public static RestartParent? TryOpen(int processId, long startedUtcTicks)
    {
        if (processId <= 0 || processId == Environment.ProcessId || startedUtcTicks <= 0
            || startedUtcTicks > DateTime.MaxValue.Ticks)
            return null;
        Process? process = null;
        try
        {
            process = Process.GetProcessById(processId);
            if (process.HasExited || process.StartTime.ToUniversalTime().Ticks != startedUtcTicks)
            {
                process.Dispose();
                return null;
            }
            return new RestartParent(process);
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or Win32Exception or NotSupportedException)
        {
            process?.Dispose();
            return null;
        }
    }

    public async Task<bool> WaitAsync(TimeSpan timeout, CancellationToken cancellationToken)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(timeout);
        try
        {
            await _process.WaitForExitAsync(deadline.Token).ConfigureAwait(false);
            return true;
        }
        catch (Exception ex) when (ex is OperationCanceledException or InvalidOperationException or Win32Exception)
        {
            return false;
        }
    }

    public void Dispose() => _process.Dispose();
}

public enum StartupDisposition
{
    Ready,
    AlreadyRunning,
    GuardUnavailable,
    RestartFailed
}

public sealed record StartupAuthorization(StartupDisposition Disposition, StartupInstanceLease? Lease);

/// <summary>Holds the per-user instance guard until its owning process exits.</summary>
public sealed class StartupInstanceLease : IDisposable
{
    private readonly FileStream _stream;

    internal StartupInstanceLease(FileStream stream) => _stream = stream;

    public void Dispose() => _stream.Dispose();
}

/// <summary>Completes the restart protocol before any application window or backend is created.</summary>
public static class RestartBootstrap
{
    public const string Argument = "--restart-wait";
    public const string PipePrefix = "MbdGitTool-Restart-";

    public static string InstanceGuardPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "MbdGitTool", "host-instance.lock");

    public static async Task<StartupAuthorization> AuthorizeWithInstanceGuardAsync(
        string[] args,
        TimeSpan connectionTimeout,
        TimeSpan parentTimeout,
        string guardPath,
        CancellationToken cancellationToken)
    {
        if (!await ValidateRestartProtocolAsync(args, connectionTimeout, parentTimeout, cancellationToken)
                .ConfigureAwait(false))
            return new StartupAuthorization(StartupDisposition.RestartFailed, null);

        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!Path.IsPathFullyQualified(guardPath))
                return new StartupAuthorization(StartupDisposition.GuardUnavailable, null);
            var path = Path.GetFullPath(guardPath);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            try
            {
                var stream = new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
                return new StartupAuthorization(StartupDisposition.Ready, new StartupInstanceLease(stream));
            }
            catch (IOException ex) when (OperatingSystem.IsWindows() && (ex.HResult & 0xFFFF) is 32 or 33)
            {
                return new StartupAuthorization(StartupDisposition.AlreadyRunning, null);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException
            or NotSupportedException or OperationCanceledException or System.Security.SecurityException)
        {
            return new StartupAuthorization(StartupDisposition.GuardUnavailable, null);
        }
    }

    private static Task<bool> ValidateRestartProtocolAsync(
        string[] args,
        TimeSpan connectionTimeout,
        TimeSpan parentTimeout,
        CancellationToken cancellationToken) =>
        args.Length == 0 || !string.Equals(args[0], Argument, StringComparison.Ordinal)
            ? Task.FromResult(true)
            : WaitAsync(args, connectionTimeout, parentTimeout, cancellationToken);

    public static async Task<bool> WaitAsync(
        string[] args,
        TimeSpan connectionTimeout,
        TimeSpan parentTimeout,
        CancellationToken cancellationToken)
    {
        if (args.Length != 4 || args[0] != Argument
            || !int.TryParse(args[1], NumberStyles.None, CultureInfo.InvariantCulture, out var processId)
            || !long.TryParse(args[2], NumberStyles.None, CultureInfo.InvariantCulture, out var started)
            || !args[3].StartsWith(PipePrefix, StringComparison.Ordinal)
            || !Guid.TryParseExact(args[3][PipePrefix.Length..], "N", out _))
            return false;

        using var parent = RestartParent.TryOpen(processId, started);
        if (parent is null) return false;
        try
        {
            using var pipe = new NamedPipeClientStream(".", args[3], PipeDirection.InOut, PipeOptions.Asynchronous);
            using (var connectDeadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
            {
                connectDeadline.CancelAfter(connectionTimeout);
                await pipe.ConnectAsync(connectDeadline.Token).ConfigureAwait(false);
            }
            using (var decisionDeadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
            {
                decisionDeadline.CancelAfter(parentTimeout);
                await pipe.WriteAsync(new byte[] { (byte)'R' }, decisionDeadline.Token).ConfigureAwait(false);
                await pipe.FlushAsync(decisionDeadline.Token).ConfigureAwait(false);
                var decision = new byte[1];
                if (await pipe.ReadAsync(decision, decisionDeadline.Token).ConfigureAwait(false) != 1
                    || decision[0] != (byte)'C')
                    return false;
                await pipe.WriteAsync(new byte[] { (byte)'W' }, decisionDeadline.Token).ConfigureAwait(false);
                await pipe.FlushAsync(decisionDeadline.Token).ConfigureAwait(false);
            }
            return await parent.WaitAsync(parentTimeout, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException
            or OperationCanceledException or TimeoutException)
        {
            return false;
        }
    }
}
