using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace Marb.Host.Windows;

public enum BackgroundRunState { Completed, Deferred, PolicyStopped, TimedOut }
public sealed record BackgroundRunResult(BackgroundRunState State, uint? ExitCode = null);

/// Trusted, already verified binaries only; call under a dedicated unprivileged worker
/// account, never from the SYSTEM supervisor IPC. Job limits are not a filesystem or
/// network sandbox. Output is file-based; workers own bounded private staging and validation.
public sealed class WindowsBackgroundRunner
{
    public async Task<BackgroundRunResult> RunAsync(string executable, IReadOnlyList<string> args,
        string workingDirectory, int cpuPercent, long memoryBytes, TimeSpan timeout,
        Func<CancellationToken, ValueTask<bool>> shouldContinue, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(args);
        ArgumentNullException.ThrowIfNull(shouldContinue);
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
        if (!Path.IsPathFullyQualified(executable) || !Path.IsPathFullyQualified(workingDirectory) ||
            !File.Exists(executable) || !Directory.Exists(workingDirectory))
            throw new ArgumentException("An existing absolute executable and working directory are required.");
        if (cpuPercent is < 1 or > 100 || memoryBytes < 64L * 1024 * 1024 || timeout <= TimeSpan.Zero ||
            timeout > TimeSpan.FromHours(24)) throw new ArgumentOutOfRangeException(nameof(cpuPercent));
        ct.ThrowIfCancellationRequested();
        if (!await shouldContinue(ct).ConfigureAwait(false)) return new(BackgroundRunState.Deferred);
        var command = string.Join(" ", new[] { QuoteArgument(executable) }.Concat(args.Select(QuoteArgument)));
        if (command.Length >= 32767) throw new ArgumentException("Windows command line too long.");
        using var job = CreateJobObjectW(IntPtr.Zero, null);
        if (job.IsInvalid) throw LastError();
        var limits = new ExtendedLimits
        {
            Basic = new BasicLimits { LimitFlags = 0x2000 | 0x200 | 0x8, ActiveProcessLimit = 4 },
            JobMemoryLimit = (UIntPtr)checked((ulong)memoryBytes)
        };
        if (!SetExtended(job, 9, ref limits, (uint)Marshal.SizeOf<ExtendedLimits>())) throw LastError();
        var cpu = new CpuLimits { Flags = 1 | 4, Rate = (uint)cpuPercent * 100 };
        if (!SetCpu(job, 15, ref cpu, (uint)Marshal.SizeOf<CpuLimits>())) throw LastError();
        var startup = new StartupInfo { Size = (uint)Marshal.SizeOf<StartupInfo>() };
        if (!CreateProcessW(executable, new StringBuilder(command), IntPtr.Zero, IntPtr.Zero, false,
            0x4 | 0x4000 | 0x08000000, IntPtr.Zero, workingDirectory, ref startup, out var pi))
            throw LastError();
        using var process = new SafeFileHandle(pi.Process, true);
        using var thread = new SafeFileHandle(pi.Thread, true);
        bool assigned = false;
        try
        {
            if (!AssignProcessToJobObject(job, process)) throw LastError();
            assigned = true;
            ct.ThrowIfCancellationRequested();
            if (ResumeThread(thread) == uint.MaxValue) throw LastError();
            var timer = Stopwatch.StartNew();
            var nextCheck = TimeSpan.Zero;
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                var wait = WaitForSingleObject(process, 0);
                if (wait == 0)
                {
                    if (!GetExitCodeProcess(process, out var code)) throw LastError();
                    return new(BackgroundRunState.Completed, code);
                }
                if (wait != 258) throw LastError();
                if (timer.Elapsed >= timeout) return new(BackgroundRunState.TimedOut);
                if (timer.Elapsed >= nextCheck)
                {
                    if (!await shouldContinue(ct).ConfigureAwait(false)) return new(BackgroundRunState.PolicyStopped);
                    nextCheck = timer.Elapsed + TimeSpan.FromSeconds(1);
                }
                await Task.Delay(100, ct).ConfigureAwait(false);
            }
        }
        finally
        {
            // If assignment failed the child is still suspended and NOT covered by the job.
            // After successful assignment, closing the job kills the entire process tree.
            if (!assigned && !TerminateProcess(process, 1)) throw LastError();
        }
    }

    // Windows CRT argument encoding, not cmd.exe shell escaping. Do not invoke a shell
    // with untrusted data. Every argument is quoted including trailing backslashes.
    public static string QuoteArgument(string value)
    {
        ArgumentNullException.ThrowIfNull(value);
        if (value.Contains('\0')) throw new ArgumentException("NUL in argument.");
        var result = new StringBuilder("\"");
        int slashes = 0;
        foreach (char ch in value)
        {
            if (ch == '\\') { slashes++; continue; }
            if (ch == '"') result.Append('\\', slashes * 2 + 1);
            else result.Append('\\', slashes);
            slashes = 0;
            result.Append(ch);
        }
        result.Append('\\', slashes * 2);
        return result.Append('"').ToString();
    }

    private static Win32Exception LastError() => new(Marshal.GetLastWin32Error());

    [StructLayout(LayoutKind.Sequential)]
    private struct BasicLimits
    {
        public long PerProcessTime, PerJobTime;
        public uint LimitFlags;
        public UIntPtr MinimumWorkingSet, MaximumWorkingSet;
        public uint ActiveProcessLimit;
        public UIntPtr Affinity;
        public uint PriorityClass, SchedulingClass;
    }
    [StructLayout(LayoutKind.Sequential)]
    private struct IoCounters
    {
        public ulong ReadOperations, WriteOperations, OtherOperations, ReadBytes, WriteBytes, OtherBytes;
    }
    [StructLayout(LayoutKind.Sequential)]
    private struct ExtendedLimits
    {
        public BasicLimits Basic;
        public IoCounters Io;
        public UIntPtr ProcessMemoryLimit, JobMemoryLimit, PeakProcessMemory, PeakJobMemory;
    }
    [StructLayout(LayoutKind.Sequential)]
    private struct CpuLimits { public uint Flags, Rate; }
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct StartupInfo
    {
        public uint Size;
        public IntPtr Reserved, Desktop, Title;
        public uint X, Y, XSize, YSize, XChars, YChars, FillAttribute, Flags;
        public ushort ShowWindow, ReservedSize;
        public IntPtr ReservedPointer, StdInput, StdOutput, StdError;
    }
    [StructLayout(LayoutKind.Sequential)]
    private struct ProcessInfo { public IntPtr Process, Thread; public uint ProcessId, ThreadId; }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateJobObjectW(IntPtr attributes, string? name);
    [DllImport("kernel32.dll", EntryPoint = "SetInformationJobObject", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetExtended(SafeFileHandle job, int infoClass, ref ExtendedLimits info, uint length);
    [DllImport("kernel32.dll", EntryPoint = "SetInformationJobObject", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetCpu(SafeFileHandle job, int infoClass, ref CpuLimits info, uint length);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreateProcessW(string applicationName, StringBuilder commandLine,
        IntPtr processAttributes, IntPtr threadAttributes, [MarshalAs(UnmanagedType.Bool)] bool inherit,
        uint flags, IntPtr environment, string currentDirectory, ref StartupInfo startup, out ProcessInfo info);
    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AssignProcessToJobObject(SafeFileHandle job, SafeFileHandle process);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint ResumeThread(SafeFileHandle thread);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint WaitForSingleObject(SafeFileHandle handle, uint milliseconds);
    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetExitCodeProcess(SafeFileHandle process, out uint exitCode);
    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool TerminateProcess(SafeFileHandle process, uint exitCode);
}
