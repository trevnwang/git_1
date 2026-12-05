using System;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32.SafeHandles;

namespace MbdGitTool.Host.Services;

/// <summary>Starts a redirected process inside a non-breakaway job before its first thread runs.</summary>
public sealed class WindowsJobProcess : IDisposable
{
    private const uint HandleFlagInherit = 1;
    private const uint StartfUseStdHandles = 0x100;
    private const uint ExtendedStartupInfoPresent = 0x80000;
    private const uint CreateUnicodeEnvironment = 0x400;
    private const uint CreateNoWindow = 0x08000000;
    private const uint JobKillOnClose = 0x2000;
    private const nuint AttributeHandleList = 0x00020002;
    private const nuint AttributeJobList = 0x0002000d;
    private const uint WaitObject0 = 0;
    private const uint WaitTimeout = 258;
    private readonly SafeFileHandle _job;
    private readonly SafeFileHandle _root;
    private int _disposed;

    private WindowsJobProcess(SafeFileHandle job, SafeFileHandle root, StreamReader stdout,
        StreamReader stderr, StreamWriter? stdin)
    {
        _job = job;
        _root = root;
        StandardOutput = stdout;
        StandardError = stderr;
        StandardInput = stdin;
    }

    public StreamReader StandardOutput { get; }
    public StreamReader StandardError { get; }
    public StreamWriter? StandardInput { get; }

    public static WindowsJobProcess Start(ProcessStartInfo info)
    {
        ArgumentNullException.ThrowIfNull(info);
        if (info.UseShellExecute || !info.RedirectStandardOutput || !info.RedirectStandardError
            || !string.IsNullOrEmpty(info.Arguments))
            throw new InvalidOperationException("Isolated processes require redirected output and ArgumentList.");

        SafeFileHandle? job = null;
        SafeFileHandle? root = null;
        SafeFileHandle? outRead = null;
        SafeFileHandle? outWrite = null;
        SafeFileHandle? errRead = null;
        SafeFileHandle? errWrite = null;
        SafeFileHandle? inRead = null;
        SafeFileHandle? inWrite = null;
        StreamReader? stdout = null;
        StreamReader? stderr = null;
        StreamWriter? stdin = null;
        IntPtr attributes = IntPtr.Zero;
        IntPtr handles = IntPtr.Zero;
        IntPtr jobList = IntPtr.Zero;
        var attributesInitialized = false;
        GCHandle environmentPin = default;
        char[]? environment = null;
        try
        {
            job = CreateJobObject(IntPtr.Zero, null);
            if (job.IsInvalid) ThrowLastError();
            var limits = new JobExtendedLimits { Basic = new JobBasicLimits { LimitFlags = JobKillOnClose } };
            if (!SetInformationJobObject(job, 9, ref limits, (uint)Marshal.SizeOf<JobExtendedLimits>()))
                ThrowLastError();

            var security = new SecurityAttributes
            {
                Length = Marshal.SizeOf<SecurityAttributes>(),
                InheritHandle = true
            };
            CreateRedirectedPipe(ref security, out outRead, out outWrite);
            CreateRedirectedPipe(ref security, out errRead, out errWrite);
            if (!SetHandleInformation(outRead, HandleFlagInherit, 0)
                || !SetHandleInformation(errRead, HandleFlagInherit, 0))
                ThrowLastError();
            if (info.RedirectStandardInput)
            {
                CreateRedirectedPipe(ref security, out inRead, out inWrite);
                if (!SetHandleInformation(inWrite, HandleFlagInherit, 0)) ThrowLastError();
            }
            else
            {
                inRead = DuplicateStandardInput(ref security);
            }

            stdout = new StreamReader(new FileStream(outRead, FileAccess.Read, 4096, false),
                info.StandardOutputEncoding ?? Console.OutputEncoding, true, 4096);
            outRead = null;
            stderr = new StreamReader(new FileStream(errRead, FileAccess.Read, 4096, false),
                info.StandardErrorEncoding ?? Console.OutputEncoding, true, 4096);
            errRead = null;
            if (inWrite is not null)
            {
                stdin = new StreamWriter(new FileStream(inWrite, FileAccess.Write, 4096, false),
                    info.StandardInputEncoding ?? Console.InputEncoding, 4096) { AutoFlush = true };
                inWrite = null;
            }

            nuint attributeSize = 0;
            _ = InitializeProcThreadAttributeList(IntPtr.Zero, 2, 0, ref attributeSize);
            if (attributeSize == 0) ThrowLastError();
            attributes = Marshal.AllocHGlobal(checked((int)attributeSize));
            if (!InitializeProcThreadAttributeList(attributes, 2, 0, ref attributeSize)) ThrowLastError();
            attributesInitialized = true;

            handles = Marshal.AllocHGlobal(IntPtr.Size * 3);
            Marshal.WriteIntPtr(handles, 0, inRead.DangerousGetHandle());
            Marshal.WriteIntPtr(handles, IntPtr.Size, outWrite.DangerousGetHandle());
            Marshal.WriteIntPtr(handles, IntPtr.Size * 2, errWrite.DangerousGetHandle());
            if (!UpdateProcThreadAttribute(attributes, 0, AttributeHandleList, handles,
                    (nuint)(IntPtr.Size * 3), IntPtr.Zero, IntPtr.Zero))
                ThrowLastError();
            jobList = Marshal.AllocHGlobal(IntPtr.Size);
            Marshal.WriteIntPtr(jobList, job.DangerousGetHandle());
            if (!UpdateProcThreadAttribute(attributes, 0, AttributeJobList, jobList,
                    (nuint)IntPtr.Size, IntPtr.Zero, IntPtr.Zero))
                ThrowLastError();

            var startup = new StartupInfoEx
            {
                Startup = new StartupInfo
                {
                    Size = Marshal.SizeOf<StartupInfoEx>(),
                    Flags = StartfUseStdHandles,
                    StandardInput = inRead.DangerousGetHandle(),
                    StandardOutput = outWrite.DangerousGetHandle(),
                    StandardError = errWrite.DangerousGetHandle()
                },
                AttributeList = attributes
            };
            environment = BuildEnvironment(info);
            environmentPin = GCHandle.Alloc(environment, GCHandleType.Pinned);
            var flags = ExtendedStartupInfoPresent | CreateUnicodeEnvironment
                | (info.CreateNoWindow ? CreateNoWindow : 0);
            if (!CreateProcess(null, BuildCommandLine(info), IntPtr.Zero, IntPtr.Zero, true, flags,
                    environmentPin.AddrOfPinnedObject(),
                    string.IsNullOrWhiteSpace(info.WorkingDirectory) ? null : info.WorkingDirectory,
                    ref startup, out var created))
                ThrowLastError();

            root = new SafeFileHandle(created.Process, ownsHandle: true);
            using (var thread = new SafeFileHandle(created.Thread, ownsHandle: true)) { }
            var result = new WindowsJobProcess(job, root, stdout, stderr, stdin);
            job = null;
            root = null;
            stdout = null;
            stderr = null;
            stdin = null;
            return result;
        }
        finally
        {
            if (environment is not null) Array.Clear(environment);
            if (environmentPin.IsAllocated) environmentPin.Free();
            if (attributesInitialized) DeleteProcThreadAttributeList(attributes);
            if (attributes != IntPtr.Zero) Marshal.FreeHGlobal(attributes);
            if (handles != IntPtr.Zero) Marshal.FreeHGlobal(handles);
            if (jobList != IntPtr.Zero) Marshal.FreeHGlobal(jobList);
            outRead?.Dispose();
            outWrite?.Dispose();
            errRead?.Dispose();
            errWrite?.Dispose();
            inRead?.Dispose();
            inWrite?.Dispose();
            stdin?.Dispose();
            stdout?.Dispose();
            stderr?.Dispose();
            root?.Dispose();
            job?.Dispose();
        }
    }

    public async Task<int> WaitForExitAsync(CancellationToken cancellationToken)
    {
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var result = WaitForSingleObject(_root, 0);
            if (result == WaitObject0)
            {
                if (!GetExitCodeProcess(_root, out var exitCode)) ThrowLastError();
                return unchecked((int)exitCode);
            }
            if (result != WaitTimeout) ThrowLastError();
            await Task.Delay(20, cancellationToken).ConfigureAwait(false);
        }
    }

    internal async Task WaitForAllProcessesAsync(CancellationToken cancellationToken)
    {
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!QueryInformationJobObject(_job, 1, out var accounting,
                    (uint)Marshal.SizeOf<JobAccounting>(), out _))
                ThrowLastError();
            if (accounting.ActiveProcesses == 0) return;
            await Task.Delay(50, cancellationToken).ConfigureAwait(false);
        }
    }

    internal bool Terminate()
    {
        if (TerminateJobObject(_job, 1)) return true;
        return QueryInformationJobObject(_job, 1, out var accounting,
            (uint)Marshal.SizeOf<JobAccounting>(), out _) && accounting.ActiveProcesses == 0;
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        StandardInput?.Dispose();
        StandardOutput.Dispose();
        StandardError.Dispose();
        _root.Dispose();
        _job.Dispose();
    }

    private static void CreateRedirectedPipe(ref SecurityAttributes security,
        out SafeFileHandle read, out SafeFileHandle write)
    {
        if (!CreatePipe(out read, out write, ref security, 0)) ThrowLastError();
    }

    private static SafeFileHandle DuplicateStandardInput(ref SecurityAttributes security)
    {
        var input = GetStdHandle(-10);
        var current = GetCurrentProcess();
        if (input != IntPtr.Zero && input != new IntPtr(-1)
            && DuplicateHandle(current, input, current, out var duplicate, 0, true, 2))
            return duplicate;
        var nullInput = CreateFile("NUL", 0x80000000, 3, ref security, 3, 0, IntPtr.Zero);
        if (nullInput.IsInvalid) ThrowLastError();
        return nullInput;
    }

    private static char[] BuildEnvironment(ProcessStartInfo info)
    {
        var values = info.Environment.Where(pair => pair.Value is not null)
            .OrderBy(pair => pair.Key, StringComparer.OrdinalIgnoreCase).ToArray();
        foreach (var pair in values)
        {
            if (pair.Key.Length == 0 || pair.Key.IndexOf('\0') >= 0
                || pair.Key.IndexOf('=', pair.Key[0] == '=' ? 1 : 0) >= 0
                || pair.Value!.IndexOf('\0') >= 0)
                throw new ArgumentException("Environment contains invalid characters.");
        }
        var size = Math.Max(2, 1 + values.Sum(pair => pair.Key.Length + 1 + pair.Value!.Length + 1));
        var result = new char[size];
        var offset = 0;
        foreach (var pair in values)
        {
            pair.Key.CopyTo(0, result, offset, pair.Key.Length);
            offset += pair.Key.Length;
            result[offset++] = '=';
            pair.Value!.CopyTo(0, result, offset, pair.Value.Length);
            offset += pair.Value.Length + 1;
        }
        return result;
    }

    private static StringBuilder BuildCommandLine(ProcessStartInfo info)
    {
        var commandLine = new StringBuilder();
        AppendArgument(commandLine, info.FileName);
        foreach (var argument in info.ArgumentList)
        {
            commandLine.Append(' ');
            AppendArgument(commandLine, argument);
        }
        return commandLine;
    }

    private static void AppendArgument(StringBuilder output, string argument)
    {
        if (argument.IndexOf('\0') >= 0) throw new ArgumentException("Arguments cannot contain NUL.");
        if (argument.Length > 0 && argument.IndexOfAny(new[] { ' ', '\t', '\n', '\r', '\v', '"' }) < 0)
        {
            output.Append(argument);
            return;
        }
        output.Append('"');
        var backslashes = 0;
        foreach (var ch in argument)
        {
            if (ch == '\\') { backslashes++; continue; }
            if (ch == '"')
            {
                output.Append('\\', backslashes * 2 + 1);
                output.Append('"');
            }
            else
            {
                output.Append('\\', backslashes);
                output.Append(ch);
            }
            backslashes = 0;
        }
        output.Append('\\', backslashes * 2);
        output.Append('"');
    }

    private static void ThrowLastError() => throw new Win32Exception(Marshal.GetLastWin32Error());

    [StructLayout(LayoutKind.Sequential)]
    private struct SecurityAttributes
    {
        public int Length;
        public IntPtr SecurityDescriptor;
        [MarshalAs(UnmanagedType.Bool)] public bool InheritHandle;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct StartupInfo
    {
        public int Size;
        public IntPtr Reserved;
        public IntPtr Desktop;
        public IntPtr Title;
        public int X, Y, XSize, YSize, XCountChars, YCountChars, FillAttribute;
        public uint Flags;
        public ushort ShowWindow, Reserved2Size;
        public IntPtr Reserved2, StandardInput, StandardOutput, StandardError;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct StartupInfoEx { public StartupInfo Startup; public IntPtr AttributeList; }

    [StructLayout(LayoutKind.Sequential)]
    private struct ProcessInformation { public IntPtr Process, Thread; public uint ProcessId, ThreadId; }

    [StructLayout(LayoutKind.Sequential)]
    private struct JobBasicLimits
    {
        public long PerProcessUserTime, PerJobUserTime;
        public uint LimitFlags;
        public nuint MinimumWorkingSet, MaximumWorkingSet;
        public uint ActiveProcessLimit;
        public nuint Affinity;
        public uint PriorityClass, SchedulingClass;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct IoCounters
    {
        public ulong ReadOperations, WriteOperations, OtherOperations, ReadBytes, WriteBytes, OtherBytes;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct JobExtendedLimits
    {
        public JobBasicLimits Basic;
        public IoCounters Io;
        public nuint ProcessMemory, JobMemory, PeakProcessMemory, PeakJobMemory;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct JobAccounting
    {
        public long TotalUser, TotalKernel, PeriodUser, PeriodKernel;
        public uint PageFaults, TotalProcesses, ActiveProcesses, TerminatedProcesses;
    }

    [DllImport("kernel32.dll", EntryPoint = "CreateJobObjectW", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern SafeFileHandle CreateJobObject(IntPtr security, string? name);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetInformationJobObject(SafeFileHandle job, int informationClass, ref JobExtendedLimits information, uint length);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool QueryInformationJobObject(SafeFileHandle job, int informationClass, out JobAccounting information, uint length, out uint returnLength);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool TerminateJobObject(SafeFileHandle job, uint exitCode);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CreatePipe(out SafeFileHandle read, out SafeFileHandle write, ref SecurityAttributes security, uint size);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetHandleInformation(SafeFileHandle handle, uint mask, uint flags);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr GetStdHandle(int standardHandle);
    [DllImport("kernel32.dll")]
    private static extern IntPtr GetCurrentProcess();
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool DuplicateHandle(IntPtr sourceProcess, IntPtr source, IntPtr targetProcess,
        out SafeFileHandle target, uint access, bool inherit, uint options);
    [DllImport("kernel32.dll", EntryPoint = "CreateFileW", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern SafeFileHandle CreateFile(string path, uint access, uint share, ref SecurityAttributes security,
        uint disposition, uint flags, IntPtr template);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool InitializeProcThreadAttributeList(IntPtr list, int count, uint flags, ref nuint size);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool UpdateProcThreadAttribute(IntPtr list, uint flags, nuint attribute, IntPtr value,
        nuint size, IntPtr previousValue, IntPtr returnSize);
    [DllImport("kernel32.dll")]
    private static extern void DeleteProcThreadAttributeList(IntPtr list);
    [DllImport("kernel32.dll", EntryPoint = "CreateProcessW", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool CreateProcess(string? application, StringBuilder commandLine, IntPtr processAttributes,
        IntPtr threadAttributes, bool inheritHandles, uint flags, IntPtr environment, string? currentDirectory,
        ref StartupInfoEx startup, out ProcessInformation process);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint WaitForSingleObject(SafeFileHandle handle, uint milliseconds);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetExitCodeProcess(SafeFileHandle process, out uint exitCode);
}
