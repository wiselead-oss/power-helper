using System.Diagnostics;
using System.Runtime.InteropServices;
using PowerHelper.Abstractions;
using PowerHelper.Models;

namespace PowerHelper.Windows;

/// <summary>
/// Launches an allowlisted executable after the discrete GPU has been enabled.
///
/// <para>
/// Power Helper itself runs elevated (administrator), so a plain <see cref="Process.Start"/>
/// would spawn the launched app elevated too — breaking drag-and-drop via UIPI and causing
/// files or launchers (like Steam) to misbehave. This class duplicates the desktop shell's
/// medium-integrity token via <c>CreateProcessWithTokenW</c> (the standard Windows
/// de-elevation pattern) and falls back to <see cref="Process.Start"/> if Explorer is
/// unavailable.
/// </para>
/// </summary>
public sealed class WindowsAppLauncher : IAppLauncher
{
    private const uint ProcessQueryLimitedInformation = 0x1000;
    private const uint TokenDuplicate = 0x0002;
    private const uint TokenQuery = 0x0008;
    private const uint TokenAssignPrimary = 0x0001;
    private const uint TokenAdjustDefault = 0x0080;
    private const uint TokenAdjustSessionId = 0x0100;
    private const uint DuplicatePrimaryAccess =
        TokenQuery | TokenDuplicate | TokenAssignPrimary | TokenAdjustDefault | TokenAdjustSessionId;

    private const int SecurityImpersonation = 2;
    private const int TokenPrimary = 1;
    private const uint LogonWithProfile = 0x00000001;

    public CapabilitySupport Support => CapabilitySupport.Supported;

    public bool CanLaunch(string entry) =>
        DgpuAllowlist.IsFullPath(entry) && File.Exists(entry);

    public bool Launch(string entry)
    {
        if (!CanLaunch(entry))
        {
            return false;
        }

        var workingDirectory = Path.GetDirectoryName(entry);

        if (TryLaunchDeElevated(entry, workingDirectory))
        {
            return true;
        }

        try
        {
            using var process = Process.Start(new ProcessStartInfo
            {
                FileName = entry,
                WorkingDirectory = string.IsNullOrEmpty(workingDirectory) ? string.Empty : workingDirectory,
                UseShellExecute = true,
            });
            return process is not null;
        }
        catch (Exception)
        {
            return false;
        }
    }

    private static bool TryLaunchDeElevated(string executablePath, string? workingDirectory)
    {
        var shellWindow = GetShellWindow();
        if (shellWindow == IntPtr.Zero)
        {
            return false;
        }

        _ = GetWindowThreadProcessId(shellWindow, out var shellProcessId);
        if (shellProcessId == 0)
        {
            return false;
        }

        var shellProcess = OpenProcess(ProcessQueryLimitedInformation, false, (int)shellProcessId);
        if (shellProcess == IntPtr.Zero)
        {
            return false;
        }

        var shellToken = IntPtr.Zero;
        var primaryToken = IntPtr.Zero;
        try
        {
            if (!OpenProcessToken(shellProcess, TokenDuplicate, out shellToken))
            {
                return false;
            }

            if (!DuplicateTokenEx(
                shellToken,
                DuplicatePrimaryAccess,
                IntPtr.Zero,
                SecurityImpersonation,
                TokenPrimary,
                out primaryToken))
            {
                return false;
            }

            var startupInfo = new STARTUPINFO
            {
                cb = Marshal.SizeOf<STARTUPINFO>(),
            };

            if (!CreateProcessWithTokenW(
                primaryToken,
                LogonWithProfile,
                executablePath,
                null,
                0,
                IntPtr.Zero,
                workingDirectory,
                ref startupInfo,
                out var processInfo))
            {
                return false;
            }

            CloseHandle(processInfo.hThread);
            CloseHandle(processInfo.hProcess);
            return true;
        }
        finally
        {
            if (primaryToken != IntPtr.Zero)
            {
                CloseHandle(primaryToken);
            }

            if (shellToken != IntPtr.Zero)
            {
                CloseHandle(shellToken);
            }

            CloseHandle(shellProcess);
        }
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct STARTUPINFO
    {
        public int cb;
        public string? lpReserved;
        public string? lpDesktop;
        public string? lpTitle;
        public int dwX;
        public int dwY;
        public int dwXSize;
        public int dwYSize;
        public int dwXCountChars;
        public int dwYCountChars;
        public int dwFillAttribute;
        public int dwFlags;
        public short wShowWindow;
        public short cbReserved2;
        public IntPtr lpReserved2;
        public IntPtr hStdInput;
        public IntPtr hStdOutput;
        public IntPtr hStdError;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PROCESS_INFORMATION
    {
        public IntPtr hProcess;
        public IntPtr hThread;
        public int dwProcessId;
        public int dwThreadId;
    }

    [DllImport("user32.dll")]
    private static extern IntPtr GetShellWindow();

    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint processId);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr OpenProcess(uint desiredAccess, [MarshalAs(UnmanagedType.Bool)] bool inheritHandle, int processId);

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool OpenProcessToken(IntPtr processHandle, uint desiredAccess, out IntPtr tokenHandle);

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DuplicateTokenEx(
        IntPtr existingToken,
        uint desiredAccess,
        IntPtr tokenAttributes,
        int impersonationLevel,
        int tokenType,
        out IntPtr newToken);

    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreateProcessWithTokenW(
        IntPtr token,
        uint logonFlags,
        string? applicationName,
        string? commandLine,
        uint creationFlags,
        IntPtr environment,
        string? currentDirectory,
        ref STARTUPINFO startupInfo,
        out PROCESS_INFORMATION processInformation);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(IntPtr handle);
}
