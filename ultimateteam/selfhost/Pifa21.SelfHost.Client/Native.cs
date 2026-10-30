using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;

namespace Pifa21.SelfHost.Launcher;

/// <summary>The few Win32 calls a Wine launch needs: start FIFA suspended, resume or end it, and detect Wine.</summary>
[SupportedOSPlatform("windows")]
internal static class Native
{
    private const uint CreateSuspended = 0x00000004;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct StartupInfo
    {
        public int cb;
        public string? lpReserved, lpDesktop, lpTitle;
        public int dwX, dwY, dwXSize, dwYSize, dwXCountChars, dwYCountChars, dwFillAttribute, dwFlags;
        public short wShowWindow, cbReserved2;
        public IntPtr lpReserved2, hStdInput, hStdOutput, hStdError;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct ProcessInformation
    {
        public IntPtr hProcess, hThread;
        public int dwProcessId, dwThreadId;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CreateProcessW(string? application, StringBuilder commandLine, IntPtr processAttributes, IntPtr threadAttributes,
        bool inheritHandles, uint creationFlags, IntPtr environment, string? currentDirectory, ref StartupInfo startup, out ProcessInformation info);

    [DllImport("kernel32.dll", SetLastError = true)] private static extern uint ResumeThread(IntPtr thread);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool TerminateProcess(IntPtr process, uint exitCode);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool CloseHandle(IntPtr handle);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr GetModuleHandleW(string module);
    [DllImport("kernel32.dll", CharSet = CharSet.Ansi)] private static extern IntPtr GetProcAddress(IntPtr module, string name);

    /// <summary>Whether this Windows process runs under Wine or Proton (ntdll exports wine_get_version).</summary>
    public static bool IsWine()
    {
        var ntdll = GetModuleHandleW("ntdll.dll");
        return ntdll != IntPtr.Zero && GetProcAddress(ntdll, "wine_get_version") != IntPtr.Zero;
    }

    internal sealed class SuspendedProcess : IDisposable
    {
        private IntPtr _process, _thread;

        internal SuspendedProcess(ProcessInformation info)
        {
            _process = info.hProcess;
            _thread = info.hThread;
            ProcessId = info.dwProcessId;
        }

        public int ProcessId { get; }

        public void Resume()
        {
            if (ResumeThread(_thread) == uint.MaxValue) throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
            Dispose();
        }

        public void Terminate()
        {
            if (_process != IntPtr.Zero) TerminateProcess(_process, 1);
            Dispose();
        }

        public void Dispose()
        {
            if (_thread != IntPtr.Zero) { CloseHandle(_thread); _thread = IntPtr.Zero; }
            if (_process != IntPtr.Zero) { CloseHandle(_process); _process = IntPtr.Zero; }
        }
    }

    public static SuspendedProcess StartSuspended(string path)
    {
        var startup = new StartupInfo { cb = Marshal.SizeOf<StartupInfo>() };
        var commandLine = new StringBuilder($"\"{path}\"");
        if (!CreateProcessW(path, commandLine, IntPtr.Zero, IntPtr.Zero, false, CreateSuspended, IntPtr.Zero,
                Path.GetDirectoryName(path), ref startup, out var info))
            throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
        return new SuspendedProcess(info);
    }
}
