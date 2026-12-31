using System.Runtime.InteropServices;

namespace Sanitization.TestGate;

internal static partial class Native
{
    private const int JobObjectBasicProcessIdList = 3;
    private const int JobObjectExtendedLimitInformation = 9;
    private const uint KillOnJobClose = 0x2000;
    private const uint LimitPriorityClass = 0x20;
    private const uint LimitAffinity = 0x10;
    private const uint BelowNormalPriority = 0x4000;
    private const int GwlExStyle = -20;
    private const long WsExNoActivate = 0x08000000;
    private const long WsExToolWindow = 0x00000080;

    [StructLayout(LayoutKind.Sequential)]
    private struct BasicLimit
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
    private struct IoCounters
    {
        public ulong A, B, C, D, E, F;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ExtendedLimit
    {
        public BasicLimit Basic;
        public IoCounters Io;
        public nuint ProcessMemoryLimit;
        public nuint JobMemoryLimit;
        public nuint PeakProcessMemoryUsed;
        public nuint PeakJobMemoryUsed;
    }

    [LibraryImport("kernel32.dll", EntryPoint = "CreateJobObjectW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    private static partial nint CreateJobObject(nint attributes, string? name);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static unsafe partial bool SetInformationJobObject(nint job, int infoClass, void* info, uint length);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static unsafe partial bool QueryInformationJobObject(nint job, int infoClass, void* info, uint length, out uint returned);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool AssignProcessToJobObject(nint job, nint process);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool TerminateJobObject(nint job, uint exitCode);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    private static partial nint OpenProcess(uint access, [MarshalAs(UnmanagedType.Bool)] bool inherit, uint pid);

    [LibraryImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CloseHandle(nint handle);

    [LibraryImport("kernel32.dll")]
    private static partial nint GetCurrentProcess();

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetProcessAffinityMask(nint process, out nuint own, out nuint system);

    [LibraryImport("kernel32.dll", EntryPoint = "QueryFullProcessImageNameW", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static unsafe partial bool QueryFullProcessImageName(nint process, uint flags, char* name, ref uint size);

    [LibraryImport("kernel32.dll")]
    private static partial nint GetStdHandle(int which);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetHandleInformation(nint handle, uint mask, uint flags);

    [LibraryImport("user32.dll")]
    private static partial nint GetForegroundWindow();

    [LibraryImport("user32.dll")]
    private static partial uint GetWindowThreadProcessId(nint hwnd, out uint pid);

    [StructLayout(LayoutKind.Sequential)]
    private struct Box
    {
        public int Left, Top, Right, Bottom;
    }

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetWindowRect(nint hwnd, out Box box);

    [LibraryImport("ntdll.dll")]
    private static partial int NtSuspendProcess(nint process);

    [LibraryImport("ntdll.dll")]
    private static partial int NtResumeProcess(nint process);

    [LibraryImport("user32.dll", EntryPoint = "GetWindowLongPtrW")]
    private static partial nint GetWindowLongPtr(nint hwnd, int index);

    [LibraryImport("user32.dll", EntryPoint = "SetWindowLongPtrW")]
    private static partial nint SetWindowLongPtr(nint hwnd, int index, nint value);

    public static unsafe nint NewJob()
    {
        var job = CreateJobObject(0, null);
        if (job == 0) return 0;
        SetCores(job, false);
        return job;
    }

    public static ulong QuietCores(ulong all)
    {
        var count = System.Numerics.BitOperations.PopCount(all);
        var keep = Math.Max(2, count / 4);
        for (var bit = 0; bit < 64 && count > keep; bit++)
        {
            if ((all & (1UL << bit)) == 0) continue;
            all &= ~(1UL << bit);
            count--;
        }
        return all;
    }

    public static unsafe bool SetCores(nint job, bool few)
    {
        if (job == 0) return false;
        var info = new ExtendedLimit { Basic = new BasicLimit { LimitFlags = KillOnJobClose | LimitPriorityClass, PriorityClass = BelowNormalPriority } };
        if (GetProcessAffinityMask(GetCurrentProcess(), out var own, out _) && own != 0)
        {
            info.Basic.LimitFlags |= LimitAffinity;
            info.Basic.Affinity = few ? (nuint)QuietCores(own) : own;
        }
        return SetInformationJobObject(job, JobObjectExtendedLimitInformation, &info, (uint)sizeof(ExtendedLimit));
    }

    public static unsafe string? ProcessPath(int pid)
    {
        var handle = OpenProcess(0x1000, false, (uint)pid);
        if (handle == 0) return null;
        try
        {
            var buffer = stackalloc char[1024];
            uint size = 1024;
            return QueryFullProcessImageName(handle, 0, buffer, ref size) ? new string(buffer, 0, (int)size) : null;
        }
        finally { CloseHandle(handle); }
    }

    public static uint FocusedProcess()
    {
        var window = GetForegroundWindow();
        if (window == 0) return 0;
        GetWindowThreadProcessId(window, out var pid);
        return pid;
    }

    public static (int X, int Y)? Middle(nint window) =>
        window != 0 && GetWindowRect(window, out var b) && b.Right > b.Left && b.Bottom > b.Top ? ((b.Left + b.Right) / 2, (b.Top + b.Bottom) / 2) : null;

    public static void KeepOutputToMyself()
    {
        foreach (var which in (int[])[-10, -11, -12])
        {
            var handle = GetStdHandle(which);
            if (handle is not 0 and not -1) SetHandleInformation(handle, 1, 0);
        }
    }

    public static void Assign(nint job, nint process)
    {
        if (job != 0) AssignProcessToJobObject(job, process);
    }

    public static void Kill(nint job)
    {
        if (job != 0) TerminateJobObject(job, 1);
    }

    public static unsafe List<uint> Members(nint job)
    {
        if (job == 0) return [];
        const int max = 1024;
        var buffer = stackalloc byte[8 + max * sizeof(nuint)];
        if (!QueryInformationJobObject(job, JobObjectBasicProcessIdList, buffer, (uint)(8 + max * sizeof(nuint)), out _)) return [];
        var count = *(uint*)(buffer + 4);
        var ids = (nuint*)(buffer + 8);
        var list = new List<uint>();
        for (var i = 0; i < count && i < max; i++) list.Add((uint)ids[i]);
        return list;
    }

    public static void Freeze(nint job, bool freeze)
    {
        foreach (var pid in Members(job))
        {
            var handle = OpenProcess(0x0800, false, pid);
            if (handle == 0) continue;
            if (freeze) NtSuspendProcess(handle);
            else NtResumeProcess(handle);
            CloseHandle(handle);
        }
    }

    public static void NoActivate(nint hwnd)
    {
        if (hwnd == 0) return;
        var style = (long)GetWindowLongPtr(hwnd, GwlExStyle);
        SetWindowLongPtr(hwnd, GwlExStyle, (nint)(style | WsExNoActivate | WsExToolWindow));
    }
}
