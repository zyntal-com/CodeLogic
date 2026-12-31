using System.Runtime.InteropServices;
using System.ComponentModel;

namespace CodeLogic.Framework.Application.Plugins.Secure;

internal static unsafe class WindowsNative
{
    internal static void Check(bool success)
    {
        if (!success) throw new Win32Exception(Marshal.GetLastWin32Error());
    }

    // Windows 64-bit ABI only.
    [StructLayout(LayoutKind.Explicit, Size = 112)]
    internal struct Startup
    {
        [FieldOffset(0)] public int Size;
        [FieldOffset(60)] public uint Flags;
        [FieldOffset(80)] public nint Input;
        [FieldOffset(88)] public nint Output;
        [FieldOffset(96)] public nint Error;
        [FieldOffset(104)] public nint Attributes;
    }
    [StructLayout(LayoutKind.Explicit, Size = 144)]
    internal struct Limits
    {
        [FieldOffset(16)] public uint Flags;
        [FieldOffset(40)] public uint Count;
        [FieldOffset(120)] public nuint Memory;
    }
    [StructLayout(LayoutKind.Sequential)]
    internal struct Cpu { public int Flags, Rate; }
    [StructLayout(LayoutKind.Sequential)]
    internal struct Proc { public nint Process, Thread; public int Id, ThreadId; }
    [StructLayout(LayoutKind.Sequential)]
    internal struct Caps { public nint Sid, Capabilities; public int Count, Reserved; }

    [DllImport("userenv", CharSet = CharSet.Unicode, ExactSpelling = true)]
    internal static extern int CreateAppContainerProfile(string name, string display, string description, nint capabilities, int count, out nint sid);
    [DllImport("userenv", CharSet = CharSet.Unicode, ExactSpelling = true)]
    internal static extern int DeleteAppContainerProfile(string name);
    [DllImport("advapi32")] internal static extern nint FreeSid(nint sid);
    [DllImport("advapi32", SetLastError = true)]
    internal static extern bool GetTokenInformation(nint token, int type, out int value, int size, out int returned);
    [DllImport("kernel32", SetLastError = true, CharSet = CharSet.Unicode, ExactSpelling = true)]
    internal static extern nint CreateJobObjectW(nint attrs, string? name);
    [DllImport("kernel32", SetLastError = true)]
    internal static extern bool SetInformationJobObject(nint job, int type, void* value, int length);
    [DllImport("kernel32", SetLastError = true)]
    internal static extern bool IsProcessInJob(nint process, nint job, out bool result);
    [DllImport("kernel32", SetLastError = true)]
    internal static extern bool InitializeProcThreadAttributeList(nint list, int count, int flags, ref nuint size);
    [DllImport("kernel32", SetLastError = true)]
    internal static extern bool UpdateProcThreadAttribute(nint list, int flags, nint key, void* value, nint size, nint old, nint returned);
    [DllImport("kernel32", SetLastError = true, CharSet = CharSet.Unicode, ExactSpelling = true)]
    internal static extern bool CreateProcessW(string exe, char* command, nint pa, nint ta, bool inherit, uint flags,
        char* env, string workdir, ref Startup startup, out Proc process);
    [DllImport("kernel32")] internal static extern void DeleteProcThreadAttributeList(nint list);
    [DllImport("kernel32")] internal static extern bool CloseHandle(nint handle);
    [DllImport("kernel32")] internal static extern int WaitForSingleObject(nint handle, int timeout);
    [DllImport("advapi32", SetLastError = true)] internal static extern bool OpenProcessToken(nint process, int access, out nint token);
    [DllImport("kernel32", SetLastError = true)] internal static extern uint ResumeThread(nint thread);
    [DllImport("kernel32", SetLastError = true)] internal static extern bool SetHandleInformation(nint handle, uint mask, uint flags);
    [DllImport("kernel32", SetLastError = true, CharSet = CharSet.Unicode, ExactSpelling = true)]
    internal static extern nint CreateFileW(string file, uint access, uint share, nint security, uint mode, uint flags, nint template);
}
