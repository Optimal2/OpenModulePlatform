// Compiled by Add-Type on Windows PowerShell 5.1 and PowerShell 7.
using System;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

public sealed class LocalCiLane : IDisposable
{
    [StructLayout(LayoutKind.Sequential)]
    struct StartupInfoEx
    {
        public int Size;
        public IntPtr Reserved, Desktop, Title;
        public int X, Y, Width, Height, Columns, Rows, Fill, Flags;
        public short Show, ReservedSize;
        public IntPtr ReservedBytes, Input, Output, Error, Attributes;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct ProcessInfo
    {
        public IntPtr Process, Thread;
        public int ProcessId, ThreadId;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct ExtendedLimits
    {
        public long ProcessTime, JobTime;
        public int Flags;
        public UIntPtr MinWorkingSet, MaxWorkingSet;
        public int ActiveLimit;
        public UIntPtr Affinity;
        public int Priority, Scheduling;
        public ulong Reads, Writes, Other, ReadBytes, WriteBytes, OtherBytes;
        public UIntPtr ProcessMemory, JobMemory, PeakProcessMemory, PeakJobMemory;
    }

    [DllImport("kernel32", SetLastError=true)]
    static extern SafeFileHandle CreateJobObject(IntPtr security, string name);
    [DllImport("kernel32", SetLastError=true)]
    static extern bool SetInformationJobObject(SafeFileHandle job, int kind, ref ExtendedLimits limits, int size);
    [DllImport("kernel32", SetLastError=true)]
    static extern bool InitializeProcThreadAttributeList(IntPtr list, int count, int flags, ref IntPtr size);
    [DllImport("kernel32", SetLastError=true)]
    static extern bool UpdateProcThreadAttribute(IntPtr list, int flags, IntPtr key, ref IntPtr value, IntPtr size, IntPtr previous, IntPtr returned);
    [DllImport("kernel32")]
    static extern void DeleteProcThreadAttributeList(IntPtr list);
    [DllImport("kernel32", SetLastError=true, CharSet=CharSet.Unicode)]
    static extern bool CreateProcess(string application, StringBuilder command, IntPtr processSecurity,
        IntPtr threadSecurity, bool inherit, int flags, IntPtr environment, string directory,
        ref StartupInfoEx startup, out ProcessInfo info);
    [DllImport("kernel32", SetLastError=true)]
    static extern uint WaitForSingleObject(SafeFileHandle process, uint milliseconds);
    [DllImport("kernel32", SetLastError=true)]
    static extern bool GetExitCodeProcess(SafeFileHandle process, out int code);

    readonly SafeFileHandle job = CreateJobObject(IntPtr.Zero, null);
    SafeFileHandle process;

    public void Start(string shell, string script, string directory)
    {
        // JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE. Only the parent owns a handle.
        var limits = new ExtendedLimits { Flags = 0x2000 };
        if (job.IsInvalid || !SetInformationJobObject(job, 9, ref limits, Marshal.SizeOf(limits)))
            throw new Win32Exception();

        // PROC_THREAD_ATTRIBUTE_JOB_LIST attaches the job atomically at creation.
        // Even parent death during launch cannot strand an unassigned process.
        IntPtr size = IntPtr.Zero;
        InitializeProcThreadAttributeList(IntPtr.Zero, 1, 0, ref size);
        var startup = new StartupInfoEx { Size = Marshal.SizeOf(typeof(StartupInfoEx)) };
        startup.Attributes = Marshal.AllocHGlobal(size);
        bool initialized = false;
        try
        {
            initialized = InitializeProcThreadAttributeList(startup.Attributes, 1, 0, ref size);
            IntPtr handle = job.DangerousGetHandle();
            if (!initialized || !UpdateProcThreadAttribute(startup.Attributes, 0, new IntPtr(0x2000D),
                ref handle, new IntPtr(IntPtr.Size), IntPtr.Zero, IntPtr.Zero))
                throw new Win32Exception();
            var command = new StringBuilder("\"" + shell + "\" -NoProfile -NonInteractive -WindowStyle Hidden -File \""
                + script + "\" -Directory \"" + directory + "\"");
            ProcessInfo info;
            const int CreateNoWindow = 0x08000000, ExtendedStartupInfoPresent = 0x80000;
            if (!CreateProcess(shell, command, IntPtr.Zero, IntPtr.Zero, false,
                CreateNoWindow | ExtendedStartupInfoPresent, IntPtr.Zero, null, ref startup, out info))
                throw new Win32Exception();
            process = new SafeFileHandle(info.Process, true);
            new SafeFileHandle(info.Thread, true).Dispose();
        }
        finally
        {
            if (initialized) DeleteProcThreadAttributeList(startup.Attributes);
            Marshal.FreeHGlobal(startup.Attributes);
            GC.KeepAlive(job);
        }
    }

    public int? Poll()
    {
        uint wait = WaitForSingleObject(process, 0);
        if (wait == 258) return null;
        int code;
        if (wait != 0 || !GetExitCodeProcess(process, out code)) throw new Win32Exception();
        return code;
    }

    public void Dispose()
    {
        job.Dispose();
        if (process != null && !process.IsClosed)
        {
            WaitForSingleObject(process, 5000);
            process.Dispose();
        }
    }
}
