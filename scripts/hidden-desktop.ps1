# run a program, and whatever it starts, on a Windows desktop that isn't shown, so their windows can't take the keyboard
# from whoever is using the computer. output and exit code pass through unchanged
#
#   powershell.exe -NoProfile -ExecutionPolicy Bypass -File scripts/hidden-desktop.ps1 -- <program> [arguments...]
$ErrorActionPreference = 'Stop'

Add-Type -TypeDefinition @'
using System;
using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;

public static class HiddenDesktop
{
    public static int Run(string commandLine)
    {
        // both close with this process, however it ends: the job then ends every program still running in it, and Windows
        // removes a desktop nothing uses
        IntPtr job = Check(CreateJobObjectW(IntPtr.Zero, null));
        string name = "TaskFocus-" + Process.GetCurrentProcess().Id;
        Check(CreateDesktopW(name, IntPtr.Zero, IntPtr.Zero, 0, GenericAll, IntPtr.Zero));

        var limits = new JobLimits { LimitFlags = KillOnJobClose };
        Check(SetInformationJobObject(job, ExtendedLimitInformation, ref limits, Marshal.SizeOf(limits)));

        var startup = new StartupInfo { Desktop = name, Flags = UseStdHandles,
            StdInput = Inheritable(-10), StdOutput = Inheritable(-11), StdError = Inheritable(-12) };
        startup.Size = Marshal.SizeOf(startup);
        ProcessInformation program;
        // suspended until it is in the job, so nothing it starts can be left out
        Check(CreateProcessW(null, new StringBuilder(commandLine), IntPtr.Zero, IntPtr.Zero, true, CreateSuspended, IntPtr.Zero, null, ref startup, out program));
        if (!AssignProcessToJobObject(job, program.Process))
        {
            var error = new Win32Exception();
            TerminateProcess(program.Process, 1);
            throw error;
        }
        ResumeThread(program.Thread);

        WaitForSingleObject(program.Process, Infinite);
        int exitCode;
        Check(GetExitCodeProcess(program.Process, out exitCode));
        return exitCode;
    }

    private static IntPtr Inheritable(int standardHandle)
    {
        IntPtr handle = GetStdHandle(standardHandle);
        SetHandleInformation(handle, HandleFlagInherit, HandleFlagInherit);
        return handle;
    }

    private static IntPtr Check(IntPtr handle) { Check(handle != IntPtr.Zero); return handle; }
    private static void Check(bool succeeded) { if (!succeeded) throw new Win32Exception(); }

    private const uint GenericAll = 0x10000000, KillOnJobClose = 0x2000, CreateSuspended = 0x4, Infinite = 0xFFFFFFFF;
    private const int ExtendedLimitInformation = 9, UseStdHandles = 0x100, HandleFlagInherit = 1;

    [StructLayout(LayoutKind.Sequential)]
    private struct JobLimits
    {
        public long PerProcessUserTimeLimit, PerJobUserTimeLimit;
        public uint LimitFlags;
        public UIntPtr MinimumWorkingSetSize, MaximumWorkingSetSize;
        public uint ActiveProcessLimit;
        public UIntPtr Affinity;
        public uint PriorityClass, SchedulingClass;
        public ulong ReadOperations, WriteOperations, OtherOperations, ReadBytes, WriteBytes, OtherBytes;
        public UIntPtr ProcessMemoryLimit, JobMemoryLimit, PeakProcessMemoryUsed, PeakJobMemoryUsed;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct StartupInfo
    {
        public int Size;
        public string Reserved, Desktop, Title;
        public int X, Y, Width, Height, WidthInCharacters, HeightInCharacters, FillAttribute, Flags;
        public short ShowWindow, ReservedSize;
        public IntPtr ReservedBytes, StdInput, StdOutput, StdError;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ProcessInformation { public IntPtr Process, Thread; public int ProcessId, ThreadId; }

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateDesktopW(string name, IntPtr device, IntPtr mode, int flags, uint access, IntPtr security);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateJobObjectW(IntPtr security, string name);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetInformationJobObject(IntPtr job, int kind, ref JobLimits limits, int size);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool AssignProcessToJobObject(IntPtr job, IntPtr process);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CreateProcessW(string application, StringBuilder commandLine, IntPtr processSecurity, IntPtr threadSecurity,
        bool inheritHandles, uint flags, IntPtr environment, string directory, ref StartupInfo startup, out ProcessInformation information);
    [DllImport("kernel32.dll")] private static extern IntPtr GetStdHandle(int handle);
    [DllImport("kernel32.dll")] private static extern bool SetHandleInformation(IntPtr handle, int mask, int flags);
    [DllImport("kernel32.dll")] private static extern uint ResumeThread(IntPtr thread);
    [DllImport("kernel32.dll")] private static extern bool TerminateProcess(IntPtr process, int exitCode);
    [DllImport("kernel32.dll")] private static extern uint WaitForSingleObject(IntPtr handle, uint milliseconds);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool GetExitCodeProcess(IntPtr process, out int exitCode);
}
'@

# taken as it was written: PowerShell would split an argument such as -p:SelfContained=true at its colon
$program = ([Environment]::CommandLine -split ' -- ', 2)[1]
if (-not $program) { throw 'usage: hidden-desktop.ps1 -- <program> [arguments...]' }
exit [HiddenDesktop]::Run($program)
