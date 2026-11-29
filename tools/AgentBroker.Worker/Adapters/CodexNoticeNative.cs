using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace AgentBroker.Worker.Adapters;

// Win32 objects owned by a single fixed-notice invocation.
internal static class CodexNoticeNative
{
    internal const uint CreateSuspended = 4, UnicodeEnvironment = 0x400, ExtendedStartup = 0x80000, NoWindow = 0x08000000;
    internal const uint Signaled = 0;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    internal struct StartupInfo
    {
        internal int Size;
        internal IntPtr Reserved, Desktop, Title;
        internal int X, Y, XSize, YSize, XChars, YChars, Fill, Flags;
        internal short ShowWindow, ReservedBytes;
        internal IntPtr ReservedBuffer, StdIn, StdOut, StdErr;
    }
    [StructLayout(LayoutKind.Sequential)]
    internal struct ExtendedInfo { internal StartupInfo Startup; internal IntPtr Attributes; }
    [StructLayout(LayoutKind.Sequential)]
    internal struct ChildInfo { internal IntPtr Process, Thread; internal uint Pid, Tid; }

    internal sealed class StartupAttributes : IDisposable
    {
        internal IntPtr List { get; private set; }
        private IntPtr handles;
        private bool initialized;

        internal StartupAttributes(IntPtr input, IntPtr output, IntPtr error, SafeFileHandle job)
        {
            try
            {
                nuint size = 0;
                _ = InitializeProcThreadAttributeList(IntPtr.Zero, 2, 0, ref size);
                if (size == 0 || size > 65536) throw new Win32Exception(Marshal.GetLastPInvokeError());
                List = Marshal.AllocHGlobal((int)size);
                if (!InitializeProcThreadAttributeList(List, 2, 0, ref size)) throw new Win32Exception(Marshal.GetLastPInvokeError());
                initialized = true;
                handles = Marshal.AllocHGlobal(4 * IntPtr.Size);
                Marshal.Copy(new[] { input, output, error, job.DangerousGetHandle() }, 0, handles, 4);
                if (!UpdateProcThreadAttribute(List, 0, 0x00020002, handles, (nuint)(3 * IntPtr.Size), 0, 0))
                    throw new Win32Exception(Marshal.GetLastPInvokeError());
                // PROC_THREAD_ATTRIBUTE_JOB_LIST attaches the job atomically. If the worker
                // exits immediately after CreateProcess, it cannot strand a suspended child.
                if (!UpdateProcThreadAttribute(List, 0, 0x0002000d, handles + 3 * IntPtr.Size, (nuint)IntPtr.Size, 0, 0))
                    throw new Win32Exception(Marshal.GetLastPInvokeError());
            }
            catch { Dispose(); throw; }
        }

        public void Dispose()
        {
            if (initialized) { DeleteProcThreadAttributeList(List); initialized = false; }
            Marshal.FreeHGlobal(handles); handles = 0;
            Marshal.FreeHGlobal(List); List = 0;
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct JobLimits
    {
        internal long PerProcessTime, PerJobTime;
        internal uint Flags;
        internal nuint MinimumSet, MaximumSet;
        internal uint ActiveProcesses;
        internal nuint Affinity;
        internal uint Priority, Scheduling;
    }
    [StructLayout(LayoutKind.Sequential)]
    private struct ExtendedJobLimits
    {
        internal JobLimits Basic;
        internal ulong ReadOperations, WriteOperations, OtherOperations, ReadBytes, WriteBytes, OtherBytes;
        internal nuint ProcessMemory, JobMemory, PeakProcessMemory, PeakJobMemory;
    }

    internal static SafeFileHandle NewJob()
    {
        var job = CreateJobObjectW(IntPtr.Zero, null);
        var limits = new ExtendedJobLimits { Basic = new JobLimits { Flags = 0x2000 } }; // JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE
        if (!job.IsInvalid && SetInformationJobObject(job, 9, ref limits, Marshal.SizeOf<ExtendedJobLimits>())) return job;
        int error = Marshal.GetLastPInvokeError(); job.Dispose(); throw new Win32Exception(error);
    }

    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool InitializeProcThreadAttributeList(
        IntPtr list, int count, uint flags, ref nuint size);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool UpdateProcThreadAttribute(
        IntPtr list, uint flags, nuint attribute, IntPtr value, nuint size, IntPtr previous, IntPtr returned);
    [DllImport("kernel32.dll")] private static extern void DeleteProcThreadAttributeList(IntPtr list);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateJobObjectW(IntPtr attributes, string? name);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool SetInformationJobObject(
        SafeFileHandle job, int infoClass, ref ExtendedJobLimits information, int length);
    [DllImport("kernel32.dll", SetLastError = true)] internal static extern bool IsProcessInJob(
        SafeProcessHandle process, SafeFileHandle job, out bool member);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)] internal static extern bool CreateProcessW(
        string image, StringBuilder commandLine, IntPtr processSecurity, IntPtr threadSecurity, bool inheritHandles,
        uint flags, IntPtr environment, string directory, ref ExtendedInfo startup, out ChildInfo info);
    [DllImport("kernel32.dll", SetLastError = true)] internal static extern uint ResumeThread(SafeWaitHandle thread);
    [DllImport("kernel32.dll", SetLastError = true)] internal static extern bool TerminateProcess(SafeProcessHandle process, uint exitCode);
    [DllImport("kernel32.dll")] internal static extern uint WaitForSingleObject(SafeProcessHandle process, uint milliseconds);
    [DllImport("kernel32.dll")] internal static extern bool GetExitCodeProcess(SafeProcessHandle process, out int code);
}
