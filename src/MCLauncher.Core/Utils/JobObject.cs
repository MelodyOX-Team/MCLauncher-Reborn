using System.Runtime.InteropServices;
using System.Security;

namespace MCLauncher.Core.Utils;

// 设了 KILL_ON_JOB_CLOSE 后，句柄一关（包括启动器崩溃/被强杀）内核会连带杀掉 Job 里的子进程。
// 嵌套 Job 或受限环境下创建会失败，此时 IsAvailable=false，服务方降级成普通 Kill。
public sealed class JobObject : IDisposable
{
    private IntPtr _handle;
    private bool _disposed;

    public bool IsAvailable => _handle != IntPtr.Zero;

    public JobObject()
    {
        _handle = CreateJobObject(IntPtr.Zero, null);
        if (_handle == IntPtr.Zero)
        {
            _logWarn("CreateJobObject", Marshal.GetLastWin32Error());
            return;
        }

        var info = new JOBOBJECT_EXTENDED_LIMIT_INFORMATION
        {
            BasicLimitInformation = new JOBOBJECT_BASIC_LIMIT_INFORMATION
            {
                LimitFlags = JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE,
            },
            // 不设 ProcessMemoryLimit：某些环境下 KILL_ON_JOB_CLOSE 和 JOB_MEMORY 一起会被拒。
        };

        var length = Marshal.SizeOf<JOBOBJECT_EXTENDED_LIMIT_INFORMATION>();
        if (!SetInformationJobObject(_handle, JobObjectInfoType.ExtendedLimitInformation, ref info, length))
        {
            _logWarn("SetInformationJobObject", Marshal.GetLastWin32Error());
            CloseHandle(_handle);
            _handle = IntPtr.Zero;
        }
    }

    public void AssignProcess(System.Diagnostics.Process process)
    {
        if (_disposed)
        {
            throw new ObjectDisposedException(nameof(JobObject));
        }

        if (!IsAvailable)
        {
            throw new InvalidOperationException("Job Object 不可用");
        }

        if (!AssignProcessToJobObject(_handle, process.Handle))
        {
            throw new InvalidOperationException("AssignProcessToJobObject 失败：" + Marshal.GetLastWin32Error());
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;

        if (_handle != IntPtr.Zero)
        {
            CloseHandle(_handle);
            _handle = IntPtr.Zero;
        }
    }

    private static void _logWarn(string api, int error)
    {
#if DEBUG
        System.Diagnostics.Debug.WriteLine($"[JobObject] {api} 失败：{error}");
#endif
    }

    private const int JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE = 0x2000;

    private enum JobObjectInfoType
    {
        ExtendedLimitInformation = 9,
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct JOBOBJECT_EXTENDED_LIMIT_INFORMATION
    {
        public JOBOBJECT_BASIC_LIMIT_INFORMATION BasicLimitInformation;
        public IO_COUNTERS IoInfo;
        public long ProcessMemoryLimit;
        public long JobMemoryLimit;
        public long PeakUsedProcessMemory;
        public long PeakUsedJobMemory;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct JOBOBJECT_BASIC_LIMIT_INFORMATION
    {
        public long PerProcessUserTimeLimit;
        public long PerJobUserTimeLimit;
        public int LimitFlags;
        public UIntPtr MinimumWorkingSetSize;
        public UIntPtr MaximumWorkingSetSize;
        public int ActiveProcessLimit;
        public long Affinity;
        public int PriorityClass;
        public int SchedulingClass;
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

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [SuppressUnmanagedCodeSecurity]
    private static extern IntPtr CreateJobObject(IntPtr lpJobAttributes, string? lpName);

    [DllImport("kernel32.dll", SetLastError = true)]
    [SuppressUnmanagedCodeSecurity]
    private static extern bool SetInformationJobObject(
        IntPtr hJob,
        JobObjectInfoType JobObjectInformationClass,
        ref JOBOBJECT_EXTENDED_LIMIT_INFORMATION lpJobObjectInformation,
        int cbJobObjectInformationLength);

    [DllImport("kernel32.dll", SetLastError = true)]
    [SuppressUnmanagedCodeSecurity]
    private static extern bool AssignProcessToJobObject(IntPtr hJob, IntPtr hProcess);

    [DllImport("kernel32.dll", SetLastError = true)]
    [SuppressUnmanagedCodeSecurity]
    private static extern bool CloseHandle(IntPtr hObject);
}
