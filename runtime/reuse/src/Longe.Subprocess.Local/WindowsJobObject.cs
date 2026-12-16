using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using Longe.Subprocess;

namespace Longe.Subprocess.Local;

/// <summary>一份已落地的 Windows Job 指派；句柄关闭即触发 KILL_ON_JOB_CLOSE。</summary>
public sealed class WindowsJobAssignment : IDisposable
{
    internal WindowsJobAssignment(SafeHandle handle)
    {
        Handle = handle;
    }

    internal SafeHandle Handle { get; }

    /// <inheritdoc />
    public void Dispose() => Handle.Dispose();
}

/// <summary>
/// Windows resource-envelope 兑现：每个受约束 spawn 一个匿名 Job Object，
/// <c>KILL_ON_JOB_CLOSE</c> 让句柄关闭成为后代 settle 的兜底。
/// Assign 在 <see cref="LocalSubprocessRuntime.Spawn"/> 返回前完成：不可信
/// payload 只能经后续帧到达 worker，因此 ceiling 先于 payload 建立。
/// </summary>
public static class WindowsJobObject
{
    private const int JobObjectExtendedLimitInformation = 9;
    private const uint JobObjectLimitProcessTime = 0x00000002;
    private const uint JobObjectLimitActiveProcess = 0x00000008;
    private const uint JobObjectLimitProcessMemory = 0x00000100;
    private const uint JobObjectLimitKillOnJobClose = 0x00002000;

    /// <summary>
    /// 建 job、按 envelope 设置 limit、把 <paramref name="process"/> 指入。
    /// 任何一步失败都 fail closed：释放句柄并由调用方终止进程。
    /// </summary>
    public static WindowsJobAssignment Assign(Process process, ProcessResourceEnvelope envelope)
    {
        ArgumentNullException.ThrowIfNull(process);
        ArgumentNullException.ThrowIfNull(envelope);
        if (!OperatingSystem.IsWindows())
        {
            throw new PlatformNotSupportedException("Job Objects are only available on Windows");
        }

        var job = CreateJobObjectW(IntPtr.Zero, null);
        if (job.IsInvalid)
        {
            throw new SubprocessSpawnException(
                $"CreateJobObject failed: {new System.ComponentModel.Win32Exception(Marshal.GetLastPInvokeError()).Message}");
        }

        try
        {
            var limits = new JOBOBJECT_EXTENDED_LIMIT_INFORMATION
            {
                BasicLimitInformation = new JOBOBJECT_BASIC_LIMIT_INFORMATION
                {
                    LimitFlags = JobObjectLimitKillOnJobClose,
                },
            };
            if (envelope.MaxCpuTimeSeconds is { } cpu)
            {
                limits.BasicLimitInformation.LimitFlags |= JobObjectLimitProcessTime;
                limits.BasicLimitInformation.PerProcessUserTimeLimit = cpu * 10_000_000L; // 100ns units
            }

            if (envelope.MaxProcesses is { } count)
            {
                limits.BasicLimitInformation.LimitFlags |= JobObjectLimitActiveProcess;
                limits.BasicLimitInformation.ActiveProcessLimit = (uint)Math.Min(count, uint.MaxValue);
            }

            if (envelope.MaxAddressSpaceBytes is { } commit)
            {
                limits.BasicLimitInformation.LimitFlags |= JobObjectLimitProcessMemory;
                limits.ProcessMemoryLimit = (nuint)Math.Min(commit, long.MaxValue);
            }

            if (!SetInformationJobObject(
                    job,
                    JobObjectExtendedLimitInformation,
                    ref limits,
                    (uint)Marshal.SizeOf<JOBOBJECT_EXTENDED_LIMIT_INFORMATION>()))
            {
                throw new SubprocessSpawnException(
                    $"SetInformationJobObject failed: {new System.ComponentModel.Win32Exception(Marshal.GetLastPInvokeError()).Message}");
            }

            if (!AssignProcessToJobObject(job, process.SafeHandle))
            {
                throw new SubprocessSpawnException(
                    $"AssignProcessToJobObject failed: {new System.ComponentModel.Win32Exception(Marshal.GetLastPInvokeError()).Message}");
            }

            return new WindowsJobAssignment(job);
        }
        catch
        {
            job.Dispose();
            throw;
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct IO_COUNTERS
    {
        public ulong ReadOperationCount;
        public ulong WriteOperationCount;
        public ulong OtherOperationCount;
        public ulong ReadTransferCount;
        public ulong WriteTransferCount;
        public ulong OtherTransferCount;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct JOBOBJECT_BASIC_LIMIT_INFORMATION
    {
        public long PerProcessUserTimeLimit;
        public long PerJobUserTimeLimit;
        public uint LimitFlags;
        public nuint MinimumWorkingSetSize;
        public nuint MaximumWorkingSetSize;
        public uint ActiveProcessLimit;
        public nuint Affinity;
        public uint PriorityClass;
        public uint SchedulingClass;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct JOBOBJECT_EXTENDED_LIMIT_INFORMATION
    {
        public JOBOBJECT_BASIC_LIMIT_INFORMATION BasicLimitInformation;
        public IO_COUNTERS IoInfo;
        public nuint ProcessMemoryLimit;
        public nuint JobMemoryLimit;
        public nuint PeakProcessMemoryUsed;
        public nuint PeakJobMemoryUsed;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern JobObjectHandle CreateJobObjectW(IntPtr jobAttributes, string? name);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetInformationJobObject(
        SafeHandle job,
        int infoClass,
        ref JOBOBJECT_EXTENDED_LIMIT_INFORMATION info,
        uint infoLength);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AssignProcessToJobObject(SafeHandle job, SafeHandle process);

    private sealed class JobObjectHandle : SafeHandleZeroOrMinusOneIsInvalid
    {
        public JobObjectHandle()
            : base(ownsHandle: true)
        {
        }

        protected override bool ReleaseHandle() => CloseHandle(handle);

        [DllImport("kernel32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool CloseHandle(IntPtr handle);
    }
}
