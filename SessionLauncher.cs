using System.Runtime.InteropServices;
using System.Text;

namespace CouchPilot;

// A Windows service runs in session 0, which cannot type into the desktop.
// The service starts this same program inside the signed-in session instead.
static class SessionLauncher
{
    const uint GenericAll = 0x10000000;
    const int SecurityImpersonation = 2;
    const int TokenPrimary = 1;
    const uint CreateUnicodeEnvironment = 0x00000400;
    const uint CreateNoWindow = 0x08000000;

    public static bool TryStart(string exePath, string arguments, out string error, out int pid)
    {
        error = "";
        pid = 0;

        var sessionId = WTSGetActiveConsoleSessionId();
        if (sessionId is 0 or 0xFFFFFFFF)
        {
            error = "No one is signed in yet.";
            return false;
        }

        if (!WTSQueryUserToken(sessionId, out var userToken))
        {
            error = $"Could not open the signed-in session (Windows error {Marshal.GetLastWin32Error()}).";
            return false;
        }

        try
        {
            if (!DuplicateTokenEx(userToken, GenericAll, nint.Zero, SecurityImpersonation, TokenPrimary, out var primary))
            {
                error = $"Could not duplicate the user token (Windows error {Marshal.GetLastWin32Error()}).";
                return false;
            }

            try
            {
                var haveEnv = CreateEnvironmentBlock(out var env, primary, false);
                try
                {
                    var startup = new STARTUPINFO
                    {
                        cb = Marshal.SizeOf<STARTUPINFO>(),
                        lpDesktop = "winsta0\\default"
                    };

                    var command = new StringBuilder(2048);
                    command.Append('"').Append(exePath).Append("\" ").Append(arguments);

                    var flags = CreateNoWindow;
                    if (haveEnv)
                        flags |= CreateUnicodeEnvironment;

                    var started = CreateProcessAsUser(
                        primary,
                        exePath,
                        command,
                        nint.Zero,
                        nint.Zero,
                        false,
                        flags,
                        haveEnv ? env : nint.Zero,
                        Path.GetDirectoryName(exePath),
                        ref startup,
                        out var info);

                    if (!started)
                    {
                        error = $"Could not start the page in the signed-in session (Windows error {Marshal.GetLastWin32Error()}).";
                        return false;
                    }

                    pid = info.dwProcessId;
                    CloseHandle(info.hThread);
                    CloseHandle(info.hProcess);
                    return true;
                }
                finally
                {
                    if (haveEnv)
                        DestroyEnvironmentBlock(env);
                }
            }
            finally
            {
                CloseHandle(primary);
            }
        }
        finally
        {
            CloseHandle(userToken);
        }
    }

    [DllImport("kernel32.dll")]
    static extern uint WTSGetActiveConsoleSessionId();

    [DllImport("wtsapi32.dll", SetLastError = true)]
    static extern bool WTSQueryUserToken(uint sessionId, out nint token);

    [DllImport("advapi32.dll", SetLastError = true)]
    static extern bool DuplicateTokenEx(
        nint existing,
        uint access,
        nint attributes,
        int impersonation,
        int tokenType,
        out nint primary);

    [DllImport("userenv.dll", SetLastError = true)]
    static extern bool CreateEnvironmentBlock(out nint environment, nint token, bool inherit);

    [DllImport("userenv.dll")]
    static extern bool DestroyEnvironmentBlock(nint environment);

    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    static extern bool CreateProcessAsUser(
        nint token,
        string application,
        StringBuilder commandLine,
        nint processAttributes,
        nint threadAttributes,
        bool inheritHandles,
        uint flags,
        nint environment,
        string? directory,
        ref STARTUPINFO startup,
        out PROCESS_INFORMATION process);

    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool CloseHandle(nint handle);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct STARTUPINFO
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
        public nint lpReserved2;
        public nint hStdInput;
        public nint hStdOutput;
        public nint hStdError;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct PROCESS_INFORMATION
    {
        public nint hProcess;
        public nint hThread;
        public int dwProcessId;
        public int dwThreadId;
    }
}
