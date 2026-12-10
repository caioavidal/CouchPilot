using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;

namespace CouchPilot;

static class VisibleWindows
{
    const int GwlExStyle = -20;
    const long ExToolWindow = 0x00000080;
    const long ExAppWindow = 0x00040000;
    const uint WmClose = 0x0010;
    const int SwRestore = 9;
    const int SwShow = 5;
    const uint GaRoot = 2;
    const byte VkMenu = 0x12;
    const uint KeyUp = 0x0002;
    const uint QueryLimited = 0x1000;
    const int CloakedAttribute = 14;

    static readonly HashSet<string> ShellClasses = new(StringComparer.Ordinal)
    {
        "Progman",
        "WorkerW",
        "Shell_TrayWnd",
        "Shell_SecondaryTrayWnd",
        "DV2ControlHost",
        "MsgrIMEWindowClass",
        "SysShadow",
        "Button",
        "#32768",
        "#32769",
        "IME",
        "MSCTFIME UI",
        "CiceroUIWndFrame",
        "ThumbnailDeviceHelperWnd",
        "DummyDWMListenerWindow"
    };

    static readonly HashSet<string> GhostTitles = new(StringComparer.OrdinalIgnoreCase)
    {
        "Default IME",
        "MSCTFIME UI",
        "GDI+ Window",
        "Program Manager",
        "DDE Server Window",
        "OfficePowerManagerWindow",
        "Windows Push Notifications Platform"
    };

    // Shell chrome and this app itself are not choices on the remote.
    static readonly HashSet<string> HiddenProcesses = new(StringComparer.OrdinalIgnoreCase)
    {
        "TextInputHost",
        "ShellExperienceHost",
        "StartMenuExperienceHost",
        "SearchHost",
        "SearchApp",
        "SearchUI",
        "LockApp",
        "ApplicationFrameHost",
        "SystemSettingsBroker",
        "CouchPilot"
    };

    // Terminating a critical process bugchecks Windows. Explorer is the shell.
    static readonly HashSet<string> ProtectedProcesses = new(StringComparer.OrdinalIgnoreCase)
    {
        "System",
        "Idle",
        "Registry",
        "Secure System",
        "smss",
        "csrss",
        "wininit",
        "winlogon",
        "services",
        "lsass",
        "lsm",
        "svchost",
        "dwm",
        "fontdrvhost",
        "sihost",
        "taskhostw",
        "dllhost",
        "runtimebroker",
        "ctfmon",
        "ApplicationFrameHost",
        "explorer",
        "CouchPilot",
        "SecurityHealthService",
        "MsMpEng",
        "NisSrv",
        "spoolsv",
        "audiodg",
        "unsecapp",
        "WmiPrvSE",
        "dasHost",
        "LogonUI",
        "userinit",
        "TrustedInstaller",
        "TextInputHost",
        "ShellExperienceHost",
        "StartMenuExperienceHost",
        "SearchHost",
        "LockApp"
    };

    public static IReadOnlyList<WindowInfo> List()
    {
        var names = new Dictionary<uint, string>();
        var found = new List<Hit>();
        EnumWindows((hwnd, _) =>
        {
            if (TryDescribe(hwnd, names, out var hit))
                found.Add(hit);
            return true;
        }, 0);

        found.Sort((a, b) =>
        {
            var byTitle = string.Compare(a.Title, b.Title, StringComparison.OrdinalIgnoreCase);
            return byTitle != 0
                ? byTitle
                : string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase);
        });

        if (found.Count > 80)
            found.RemoveRange(80, found.Count - 80);

        return found
            .Select(hit => new WindowInfo(hit.Hwnd.ToInt64().ToString(), hit.Title, hit.Name))
            .ToList();
    }

    public static string ForegroundName()
    {
        try
        {
            var hwnd = GetForegroundWindow();
            if (hwnd == 0)
                return "";

            var root = GetAncestor(hwnd, GaRoot);
            if (root != 0)
                hwnd = root;
            if (ShellClasses.Contains(ClassName(hwnd)))
                return "";

            var names = new Dictionary<uint, string>();
            if (TryDescribe(hwnd, names, out var hit))
                return hit.Name;

            var pid = DisplayPid(hwnd, names);
            if (pid == 0 || pid == (uint)Environment.ProcessId)
                return "";

            var name = ImageName(pid, names);
            return name.Length == 0 || HiddenProcesses.Contains(name) ? "" : name;
        }
        catch
        {
            return "";
        }
    }

    public static void Act(string? id, string action)
    {
        if (!long.TryParse(id, out var raw))
            throw new InvalidOperationException("That window is gone.");

        var hwnd = (nint)raw;
        if (!TryDescribe(hwnd, new Dictionary<uint, string>(), out var hit))
            throw new InvalidOperationException("That window is gone.");

        if (Commands.DryRun)
        {
            Log.Write($"Dry run: {action} {hit.Name}");
            return;
        }

        switch (action)
        {
            case "focus":
                Focus(hwnd);
                break;
            case "close":
                Close(hwnd);
                break;
            case "force":
                Force(hit.Pid);
                break;
            default:
                throw new InvalidOperationException("Unknown command.");
        }
    }

    static bool TryDescribe(nint hwnd, Dictionary<uint, string> names, out Hit hit)
    {
        hit = default;
        if (hwnd == 0 || !IsWindow(hwnd) || !IsWindowVisible(hwnd) || Cloaked(hwnd))
            return false;
        if (ShellClasses.Contains(ClassName(hwnd)))
            return false;

        var style = GetWindowLongPtr(hwnd, GwlExStyle).ToInt64();
        var tool = (style & ExToolWindow) != 0;
        var app = (style & ExAppWindow) != 0;
        if (tool && !app)
            return false;
        if (!HasPixels(hwnd))
            return false;

        var pid = DisplayPid(hwnd, names);
        if (pid == 0 || pid == (uint)Environment.ProcessId)
            return false;

        var name = ImageName(pid, names);
        if (name.Length == 0 || HiddenProcesses.Contains(name))
            return false;

        var title = CleanTitle(WindowTitle(hwnd));
        if (GhostTitles.Contains(title))
            return false;
        if (title.Length == 0)
        {
            if (!IsIconic(hwnd) && !Large(hwnd))
                return false;
            title = name;
        }

        hit = new Hit(hwnd, pid, title, name);
        return true;
    }

    static uint DisplayPid(nint hwnd, Dictionary<uint, string> names)
    {
        GetWindowThreadProcessId(hwnd, out var pid);
        var name = ImageName(pid, names);
        if (!name.Equals("ApplicationFrameHost", StringComparison.OrdinalIgnoreCase))
            return pid;

        uint inner = 0;
        EnumChildWindows(hwnd, (child, _) =>
        {
            GetWindowThreadProcessId(child, out var childPid);
            if (childPid == 0 || childPid == pid)
                return true;

            var childName = ImageName(childPid, names);
            if (childName.Length == 0 || childName.Equals("ApplicationFrameHost", StringComparison.OrdinalIgnoreCase))
                return true;

            inner = childPid;
            return false;
        }, 0);

        return inner != 0 ? inner : pid;
    }

    static void Focus(nint hwnd)
    {
        if (IsIconic(hwnd))
            ShowWindow(hwnd, SwRestore);

        var foreground = GetForegroundWindow();
        var foregroundThread = foreground == 0 ? 0 : GetWindowThreadProcessId(foreground, out _);
        var targetThread = GetWindowThreadProcessId(hwnd, out _);
        var currentThread = GetCurrentThreadId();
        var attachedForeground = false;
        var attachedTarget = false;

        keybd_event(VkMenu, 0, 0, 0);
        try
        {
            if (foregroundThread != 0 && foregroundThread != currentThread)
                attachedForeground = AttachThreadInput(currentThread, foregroundThread, true);
            if (targetThread != 0 && targetThread != currentThread && targetThread != foregroundThread)
                attachedTarget = AttachThreadInput(currentThread, targetThread, true);

            BringWindowToTop(hwnd);
            SetForegroundWindow(hwnd);
            ShowWindow(hwnd, IsIconic(hwnd) ? SwRestore : SwShow);
        }
        finally
        {
            if (attachedForeground)
                AttachThreadInput(currentThread, foregroundThread, false);
            if (attachedTarget)
                AttachThreadInput(currentThread, targetThread, false);
            keybd_event(VkMenu, 0, KeyUp, 0);
        }

        Thread.Sleep(40);
        if (CameForward(hwnd))
            return;

        var error = Marshal.GetLastWin32Error();
        Log.Write($"SetForegroundWindow failed with Windows error {error}.");
        throw new InvalidOperationException("The window did not come forward.");
    }

    static bool CameForward(nint hwnd)
    {
        var foreground = GetForegroundWindow();
        if (foreground == hwnd)
            return true;
        return foreground != 0 && GetAncestor(foreground, GaRoot) == hwnd;
    }

    static void Close(nint hwnd)
    {
        if (PostMessage(hwnd, WmClose, 0, 0))
            return;

        Log.Write($"Close failed with Windows error {Marshal.GetLastWin32Error()}.");
        throw new InvalidOperationException("That window is gone.");
    }

    static void Force(uint pid)
    {
        if (pid == 0 || pid == (uint)Environment.ProcessId || !SameSession(pid))
            throw new InvalidOperationException("That window can't be force closed.");

        try
        {
            using var process = Process.GetProcessById((int)pid);
            var name = process.ProcessName;
            if (ProtectedProcesses.Contains(name) || IsCritical(process))
                throw new InvalidOperationException("That window can't be force closed.");

            process.Kill();
            Log.Write($"Force closed {name}.");
        }
        catch (InvalidOperationException ex) when (ex.Message == "That window can't be force closed.")
        {
            throw;
        }
        catch (InvalidOperationException)
        {
        }
        catch (ArgumentException)
        {
        }
        catch (Exception ex)
        {
            Log.Write($"Force close failed. {ex.Message}");
            throw new InvalidOperationException("That window can't be force closed.");
        }
    }

    static bool SameSession(uint pid)
    {
        return ProcessIdToSessionId(pid, out var session)
            && ProcessIdToSessionId((uint)Environment.ProcessId, out var mine)
            && session == mine;
    }

    static bool IsCritical(Process process)
    {
        try
        {
            if (!IsProcessCritical(process.Handle, out var critical))
                return true;
            return critical;
        }
        catch (Exception ex)
        {
            Log.Write($"Could not check the process. {ex.Message}");
            return true;
        }
    }

    static bool Cloaked(nint hwnd)
    {
        var result = DwmGetWindowAttribute(hwnd, CloakedAttribute, out var cloaked, sizeof(int));
        return result == 0 && cloaked != 0;
    }

    static bool HasPixels(nint hwnd)
    {
        if (IsIconic(hwnd))
            return true;
        if (!GetWindowRect(hwnd, out var rect))
            return false;
        return rect.Right > rect.Left && rect.Bottom > rect.Top;
    }

    static bool Large(nint hwnd)
    {
        if (!GetWindowRect(hwnd, out var rect))
            return false;
        return rect.Right - rect.Left >= 320 && rect.Bottom - rect.Top >= 200;
    }

    static string ClassName(nint hwnd)
    {
        var buffer = new StringBuilder(256);
        return GetClassName(hwnd, buffer, buffer.Capacity) == 0 ? "" : buffer.ToString();
    }

    static string WindowTitle(nint hwnd)
    {
        var buffer = new char[512];
        var length = GetWindowText(hwnd, buffer, buffer.Length);
        return length <= 0 ? "" : new string(buffer, 0, length);
    }

    static string CleanTitle(string title)
    {
        if (title.IndexOfAny(['\r', '\n', '\t']) >= 0)
            title = string.Join(' ', title.Split(['\r', '\n', '\t'], StringSplitOptions.RemoveEmptyEntries));

        title = title.Trim();
        const int max = 180;
        return title.Length <= max ? title : title[..(max - 1)] + "…";
    }

    static string ImageName(uint pid, Dictionary<uint, string> names)
    {
        if (pid == 0)
            return "";
        if (names.TryGetValue(pid, out var cached))
            return cached;

        var name = QueryName(pid);
        names[pid] = name;
        return name;
    }

    static string QueryName(uint pid)
    {
        var handle = OpenProcess(QueryLimited, false, pid);
        if (handle == 0)
            return "";

        try
        {
            var buffer = new StringBuilder(1024);
            var size = buffer.Capacity;
            if (!QueryFullProcessImageName(handle, 0, buffer, ref size))
                return "";
            return Path.GetFileNameWithoutExtension(buffer.ToString());
        }
        catch
        {
            return "";
        }
        finally
        {
            CloseHandle(handle);
        }
    }

    delegate bool EnumWindowsProc(nint hwnd, nint lparam);

    [DllImport("user32.dll")]
    static extern bool EnumWindows(EnumWindowsProc proc, nint lparam);

    [DllImport("user32.dll")]
    static extern bool EnumChildWindows(nint hwnd, EnumWindowsProc proc, nint lparam);

    [DllImport("user32.dll")]
    static extern bool IsWindow(nint hwnd);

    [DllImport("user32.dll")]
    static extern bool IsWindowVisible(nint hwnd);

    [DllImport("user32.dll")]
    static extern bool IsIconic(nint hwnd);

    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW", SetLastError = true)]
    static extern nint GetWindowLongPtr(nint hwnd, int index);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    static extern int GetClassName(nint hwnd, StringBuilder name, int max);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    static extern int GetWindowText(nint hwnd, char[] text, int max);

    [DllImport("user32.dll")]
    static extern bool GetWindowRect(nint hwnd, out Rect rect);

    [DllImport("user32.dll")]
    static extern uint GetWindowThreadProcessId(nint hwnd, out uint processId);

    [DllImport("user32.dll")]
    static extern nint GetForegroundWindow();

    [DllImport("user32.dll")]
    static extern nint GetAncestor(nint hwnd, uint flags);

    [DllImport("user32.dll", SetLastError = true)]
    static extern bool SetForegroundWindow(nint hwnd);

    [DllImport("user32.dll")]
    static extern bool BringWindowToTop(nint hwnd);

    [DllImport("user32.dll")]
    static extern bool ShowWindow(nint hwnd, int command);

    [DllImport("user32.dll", SetLastError = true)]
    static extern bool AttachThreadInput(uint fromThread, uint toThread, bool attach);

    [DllImport("user32.dll")]
    static extern void keybd_event(byte vk, byte scan, uint flags, nuint extra);

    [DllImport("user32.dll", SetLastError = true)]
    static extern bool PostMessage(nint hwnd, uint message, nint wparam, nint lparam);

    [DllImport("dwmapi.dll")]
    static extern int DwmGetWindowAttribute(nint hwnd, int attribute, out int value, int size);

    [DllImport("kernel32.dll")]
    static extern uint GetCurrentThreadId();

    [DllImport("kernel32.dll", SetLastError = true)]
    static extern nint OpenProcess(uint access, bool inherit, uint pid);

    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool CloseHandle(nint handle);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern bool QueryFullProcessImageName(nint process, int flags, StringBuilder name, ref int size);

    [DllImport("kernel32.dll")]
    static extern bool ProcessIdToSessionId(uint pid, out uint sessionId);

    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool IsProcessCritical(nint process, out bool critical);

    [StructLayout(LayoutKind.Sequential)]
    struct Rect
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    readonly record struct Hit(nint Hwnd, uint Pid, string Title, string Name);
}

sealed record WindowInfo(string Id, string Title, string Name);
