using System;
using System.Collections;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using MbdGitTool.Host.Services;
using Microsoft.Win32.SafeHandles;

namespace MbdGitTool.Host.Tests;

internal sealed record GitProcessMeasurement(string Repository, string Command, uint TotalProcesses);

internal sealed class GitProcessAccounting : GitCli
{
    private static readonly BindingFlags PrivateInstance = BindingFlags.Instance | BindingFlags.NonPublic;
    private static readonly Type Registry = typeof(GitProcessRegistry);
    private static readonly object RegistrySync =
        Registry.GetField("Sync", BindingFlags.Static | BindingFlags.NonPublic)!.GetValue(null)!;
    private static readonly FieldInfo Active =
        Registry.GetField("Active", BindingFlags.Static | BindingFlags.NonPublic)!;
    private readonly ConcurrentQueue<GitProcessMeasurement> _measurements = new();
    private long _invocations;
    private int _captureJobProcesses = 1;

    public IReadOnlyCollection<GitProcessMeasurement> Measurements => _measurements.ToArray();
    public long Invocations => Interlocked.Read(ref _invocations);
    public bool CaptureJobProcesses
    {
        get => Volatile.Read(ref _captureJobProcesses) != 0;
        set => Volatile.Write(ref _captureJobProcesses, value ? 1 : 0);
    }

    public override async Task<GitResult> RunAsync(
        string workingDirectory,
        IReadOnlyList<string> arguments,
        CancellationToken cancellationToken = default,
        TimeSpan? timeout = null,
        IReadOnlyDictionary<string, string>? extraEnvironment = null)
    {
        Interlocked.Increment(ref _invocations);
        if (!CaptureJobProcesses)
            return await base.RunAsync(
                workingDirectory, arguments, cancellationToken, timeout, extraEnvironment).ConfigureAwait(false);

        Task<GitResult> operation;
        SafeFileHandle job;
        lock (RegistrySync)
        {
            var before = Registrations();
            operation = base.RunAsync(workingDirectory, arguments, cancellationToken, timeout, extraEnvironment);
            var added = Registrations().Where(item => !before.Contains(item)).ToArray();
            if (added.Length != 1)
                throw new InvalidOperationException("Unable to observe exactly one launched Git job.");
            var registered = (WindowsJobProcess)added[0].GetType().GetField("_job", PrivateInstance)!
                .GetValue(added[0])!;
            var original = (SafeFileHandle)typeof(WindowsJobProcess).GetField("_job", PrivateInstance)!
                .GetValue(registered)!;
            var current = GetCurrentProcess();
            if (!DuplicateHandle(current, original.DangerousGetHandle(), current, out job, 0, false, 2))
                throw new Win32Exception(Marshal.GetLastWin32Error());
        }

        using (job)
        {
            var result = await operation.ConfigureAwait(false);
            JobAccounting accounting;
            do
            {
                if (!QueryInformationJobObject(job, 1, out accounting,
                        (uint)Marshal.SizeOf<JobAccounting>(), out _))
                    throw new Win32Exception(Marshal.GetLastWin32Error());
                if (accounting.ActiveProcesses != 0)
                    await Task.Delay(20, cancellationToken).ConfigureAwait(false);
            }
            while (accounting.ActiveProcesses != 0);

            _measurements.Enqueue(new GitProcessMeasurement(
                workingDirectory, arguments.FirstOrDefault() ?? string.Empty, accounting.TotalProcesses));
            return result;
        }
    }

    private static HashSet<object> Registrations() =>
        ((IEnumerable)Active.GetValue(null)!).Cast<object>().ToHashSet();

    [StructLayout(LayoutKind.Sequential)]
    private struct JobAccounting
    {
        public long TotalUser, TotalKernel, PeriodUser, PeriodKernel;
        public uint PageFaults, TotalProcesses, ActiveProcesses, TerminatedProcesses;
    }

    [DllImport("kernel32.dll")]
    private static extern IntPtr GetCurrentProcess();

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool DuplicateHandle(
        IntPtr sourceProcess, IntPtr source, IntPtr targetProcess, out SafeFileHandle target,
        uint access, bool inherit, uint options);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool QueryInformationJobObject(
        SafeFileHandle job, int informationClass, out JobAccounting information, uint length, out uint returnLength);
}
