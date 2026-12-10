using System.Runtime.InteropServices;

namespace CouchPilot;

static class Commands
{
    static readonly Dictionary<string, Action> Map = Build();

    public static bool DryRun { get; } =
        string.Equals(Environment.GetEnvironmentVariable("COUCHPILOT_DRY_RUN"), "1", StringComparison.Ordinal);

    public static bool Exists(string action) => Map.ContainsKey(action);

    public static void Run(string action)
    {
        if (!Map.TryGetValue(action, out var run))
            throw new InvalidOperationException("Unknown command.");

        if (DryRun)
        {
            Log.Write($"Dry run: {action}");
            return;
        }

        run();
    }

    static Dictionary<string, Action> Build()
    {
        var map = new Dictionary<string, Action>(StringComparer.Ordinal)
        {
            ["esc"] = () => KeySender.Tap(Vk.Escape),
            ["enter"] = () => KeySender.Tap(Vk.Return),
            ["alt-tab"] = () => KeySender.Chord(Vk.Menu, Vk.Tab),
            ["alt-f4"] = () => KeySender.Chord(Vk.Menu, Vk.F4),
            ["win-d"] = () => KeySender.Chord(Vk.LWin, Vk.D),
            ["ctrl-g"] = () => KeySender.Chord(Vk.Control, Vk.G),
            ["sleep"] = Power.Sleep
        };

        for (var i = 1; i <= 12; i++)
        {
            var vk = (ushort)(Vk.F1 + i - 1);
            map["f" + i] = () => KeySender.Tap(vk);
        }

        return map;
    }
}

static class Vk
{
    public const ushort Back = 0x08;
    public const ushort Tab = 0x09;
    public const ushort Return = 0x0D;
    public const ushort Shift = 0x10;
    public const ushort Control = 0x11;
    public const ushort Menu = 0x12;
    public const ushort Escape = 0x1B;
    public const ushort Space = 0x20;
    public const ushort Left = 0x25;
    public const ushort Up = 0x26;
    public const ushort Right = 0x27;
    public const ushort Down = 0x28;
    public const ushort Delete = 0x2E;
    public const ushort LWin = 0x5B;
    public const ushort D = 0x44;
    public const ushort G = 0x47;
    public const ushort F1 = 0x70;
    public const ushort F4 = 0x73;
}

static class KeySender
{
    const int InputKeyboard = 1;
    const uint KeyUp = 0x0002;
    const uint ScanCode = 0x0008;
    const uint Extended = 0x0001;
    const uint MapVkToVsc = 0;

    static readonly Lock Gate = new();

    public static void Tap(ushort vk) => Chord(vk);

    public static void Type(char ch)
    {
        lock (Gate)
        {
            SendChar(ch, up: false);
            Thread.Sleep(12);
            SendChar(ch, up: true);
        }
    }

    public static void Chord(params ushort[] keys)
    {
        lock (Gate)
        {
            var pressed = new List<ushort>(keys.Length);
            try
            {
                foreach (var key in keys)
                {
                    Send(key, up: false);
                    pressed.Add(key);
                    Thread.Sleep(25);
                }

                Thread.Sleep(40);
            }
            finally
            {
                for (var i = pressed.Count - 1; i >= 0; i--)
                {
                    try { Send(pressed[i], up: true); }
                    catch { /* release every key that went down */ }
                }
            }
        }
    }

    static void Send(ushort vk, bool up)
    {
        var scan = (ushort)(MapVirtualKey(vk, MapVkToVsc) & 0xFF);
        uint flags = ScanCode;
        if (up)
            flags |= KeyUp;
        if (vk is Vk.LWin or Vk.Left or Vk.Up or Vk.Right or Vk.Down or Vk.Delete)
            flags |= Extended;

        var input = new INPUT
        {
            type = InputKeyboard,
            wScan = scan,
            dwFlags = flags
        };

        SendOne(input);
    }

    static void SendChar(char ch, bool up)
    {
        uint flags = 0x0004;
        if (up)
            flags |= KeyUp;

        SendOne(new INPUT
        {
            type = InputKeyboard,
            wScan = ch,
            dwFlags = flags
        });
    }

    static void SendOne(INPUT input)
    {
        var sent = SendInput(1, [input], Marshal.SizeOf<INPUT>());
        if (sent != 1)
        {
            var error = Marshal.GetLastWin32Error();
            Log.Write($"SendInput failed with Windows error {error}.");
            throw new InvalidOperationException("That key did not go through.");
        }
    }

    [DllImport("user32.dll", SetLastError = true)]
    static extern uint SendInput(uint nInputs, INPUT[] inputs, int cbSize);

    [DllImport("user32.dll")]
    static extern uint MapVirtualKey(uint code, uint mapType);

    [StructLayout(LayoutKind.Explicit, Size = 40)]
    struct INPUT
    {
        [FieldOffset(0)] public int type;
        [FieldOffset(8)] public ushort wVk;
        [FieldOffset(10)] public ushort wScan;
        [FieldOffset(12)] public uint dwFlags;
        [FieldOffset(16)] public uint time;
        [FieldOffset(24)] public nint dwExtraInfo;
    }
}

static class Typing
{
    static readonly Dictionary<string, ushort> Named = new(StringComparer.Ordinal)
    {
        ["enter"] = Vk.Return,
        ["back"] = Vk.Back,
        ["tab"] = Vk.Tab,
        ["esc"] = Vk.Escape,
        ["space"] = Vk.Space,
        ["left"] = Vk.Left,
        ["up"] = Vk.Up,
        ["right"] = Vk.Right,
        ["down"] = Vk.Down,
        ["delete"] = Vk.Delete
    };

    static readonly HashSet<char> Glyphs = new("0123456789!@#$%^&*()-_=+[]{}\\|;:'\",.<>/?`~§°");

    public static bool TrySend(string? raw, bool shift, bool ctrl, bool alt)
    {
        var key = raw?.Trim().ToLowerInvariant() ?? "";
        if (key.Length == 0 || key.Length > 8)
            return false;

        if (Named.TryGetValue(key, out var named))
        {
            SendVk(key, named, shift, ctrl, alt);
            return true;
        }

        if (key.Length != 1)
            return false;

        var ch = key[0];
        if (ch is >= 'a' and <= 'z')
        {
            if (ctrl || alt)
                SendVk(key, (ushort)('A' + ch - 'a'), shift, ctrl, alt);
            else
                SendChar(shift ? char.ToUpperInvariant(ch) : ch);
            return true;
        }

        if (ch == 'ç')
        {
            if (ctrl || alt)
                return false;
            SendChar(shift ? 'Ç' : 'ç');
            return true;
        }

        if (!Glyphs.Contains(ch) || ctrl || alt)
            return false;

        SendChar(ch);
        return true;
    }

    static void SendVk(string name, ushort vk, bool shift, bool ctrl, bool alt)
    {
        if (Commands.DryRun)
        {
            Log.Write($"Dry run: {name}");
            return;
        }

        var keys = new List<ushort>(4);
        if (ctrl) keys.Add(Vk.Control);
        if (alt) keys.Add(Vk.Menu);
        if (shift) keys.Add(Vk.Shift);
        keys.Add(vk);
        KeySender.Chord(keys.ToArray());
    }

    static void SendChar(char ch)
    {
        if (Commands.DryRun)
        {
            Log.Write("Dry run: type");
            return;
        }

        KeySender.Type(ch);
    }
}

static class MouseSender
{
    const int InputMouse = 0;
    const uint MoveFlag = 0x0001;
    const uint LeftDown = 0x0002;
    const uint LeftUp = 0x0004;
    const uint RightDown = 0x0008;
    const uint RightUp = 0x0010;

    const uint AbsoluteFlag = 0x8000;
    const uint VirtualDeskFlag = 0x4000;
    const uint WheelFlag = 0x0800;
    const uint HWheelFlag = 0x1000;

    static readonly Lock Gate = new();
    static bool leftHeld;
    static bool rightHeld;
    static long leftAt;
    static long rightAt;
    static bool aiming;
    static int aimOriginX;
    static int aimOriginY;
    static int aimLeft;
    static int aimTop;
    static int aimRight;
    static int aimBottom;
    static int aimSentX = int.MinValue;
    static int aimSentY = int.MinValue;

    public static void Move(int dx, int dy)
    {
        dx = Math.Clamp(dx, -8000, 8000);
        dy = Math.Clamp(dy, -8000, 8000);
        if (dx == 0 && dy == 0)
            return;

        if (Commands.DryRun)
        {
            Log.Write($"Dry run: move {dx},{dy}");
            return;
        }

        lock (Gate)
        {
            while (dx != 0 || dy != 0)
            {
                var stepX = Math.Clamp(dx, -800, 800);
                var stepY = Math.Clamp(dy, -800, 800);
                Send(stepX, stepY, MoveFlag);
                dx -= stepX;
                dy -= stepY;
            }
        }
    }

    public static void Aim(double yaw, double pitch, bool recenter)
    {
        yaw = Math.Clamp(yaw, -80, 80);
        pitch = Math.Clamp(pitch, -80, 80);

        if (Commands.DryRun)
        {
            Log.Write($"Dry run: aim {yaw:0.0},{pitch:0.0}");
            return;
        }

        lock (Gate)
        {
            if (recenter || !aiming)
                CaptureAim();

            var width = Math.Max(1, aimRight - aimLeft);
            var scale = width / 46.0;
            var x = (int)Math.Round(aimOriginX + yaw * scale);
            var y = (int)Math.Round(aimOriginY - pitch * scale);
            x = Math.Clamp(x, aimLeft, Math.Max(aimLeft, aimRight - 1));
            y = Math.Clamp(y, aimTop, Math.Max(aimTop, aimBottom - 1));
            if (x == aimSentX && y == aimSentY)
                return;

            aimSentX = x;
            aimSentY = y;
            Place(x, y);
        }
    }

    public static void Scroll(int dx, int dy)
    {
        dx = Math.Clamp(dx, -8000, 8000);
        dy = Math.Clamp(dy, -8000, 8000);
        if (dx == 0 && dy == 0)
            return;

        if (Commands.DryRun)
        {
            Log.Write($"Dry run: scroll {dx},{dy}");
            return;
        }

        lock (Gate)
        {
            if (dy != 0)
                Send(0, 0, WheelFlag, unchecked((uint)dy));
            if (dx != 0)
                Send(0, 0, HWheelFlag, unchecked((uint)dx));
        }
    }

    public static void Click(bool right)
    {
        if (Commands.DryRun)
        {
            Log.Write(right ? "Dry run: right click" : "Dry run: left click");
            return;
        }

        lock (Gate)
        {
            Send(0, 0, right ? RightDown : LeftDown);
            Thread.Sleep(30);
            Send(0, 0, right ? RightUp : LeftUp);
            if (right) rightHeld = false;
            else leftHeld = false;
        }
    }

    public static void Hold(bool right, bool down)
    {
        if (Commands.DryRun)
        {
            var edge = down ? "down" : "up";
            Log.Write(right ? $"Dry run: right {edge}" : $"Dry run: left {edge}");
            return;
        }

        lock (Gate)
        {
            if (right)
            {
                if (rightHeld == down)
                    return;
                if (!down)
                    PauseIfTap(rightAt);
                rightHeld = down;
                Send(0, 0, down ? RightDown : RightUp);
                if (down)
                    rightAt = Environment.TickCount64;
            }
            else
            {
                if (leftHeld == down)
                    return;
                if (!down)
                    PauseIfTap(leftAt);
                leftHeld = down;
                Send(0, 0, down ? LeftDown : LeftUp);
                if (down)
                    leftAt = Environment.TickCount64;
            }
        }
    }

    static void PauseIfTap(long downAt)
    {
        var elapsed = Environment.TickCount64 - downAt;
        if (elapsed < 30)
            Thread.Sleep((int)(30 - elapsed));
    }

    static void CaptureAim()
    {
        aiming = true;
        aimSentX = int.MinValue;
        aimSentY = int.MinValue;
        if (!GetCursorPos(out var point))
            point = new POINT();

        aimOriginX = point.X;
        aimOriginY = point.Y;
        var monitor = MonitorFromPoint(point, 2);
        var info = new MONITORINFO { cbSize = Marshal.SizeOf<MONITORINFO>() };
        if (monitor != 0 && GetMonitorInfo(monitor, ref info))
        {
            aimLeft = info.rcMonitor.Left;
            aimTop = info.rcMonitor.Top;
            aimRight = info.rcMonitor.Right;
            aimBottom = info.rcMonitor.Bottom;
        }
        else
        {
            aimLeft = GetSystemMetrics(76);
            aimTop = GetSystemMetrics(77);
            aimRight = aimLeft + GetSystemMetrics(78);
            aimBottom = aimTop + GetSystemMetrics(79);
        }

        if (aimRight <= aimLeft || aimBottom <= aimTop)
        {
            aimLeft = 0;
            aimTop = 0;
            aimRight = 1920;
            aimBottom = 1080;
        }
    }

    static void Place(int x, int y)
    {
        var left = GetSystemMetrics(76);
        var top = GetSystemMetrics(77);
        var width = GetSystemMetrics(78);
        var height = GetSystemMetrics(79);
        if (width <= 1 || height <= 1)
            return;

        var nx = (int)Math.Round((x - left) * 65535.0 / (width - 1));
        var ny = (int)Math.Round((y - top) * 65535.0 / (height - 1));
        Send(Math.Clamp(nx, 0, 65535), Math.Clamp(ny, 0, 65535), MoveFlag | AbsoluteFlag | VirtualDeskFlag);
    }

    static void Send(int dx, int dy, uint flags, uint mouseData = 0)
    {
        var input = new MOUSEINPUT
        {
            type = InputMouse,
            dx = dx,
            dy = dy,
            mouseData = mouseData,
            dwFlags = flags
        };

        var sent = SendMouse(1, [input], Marshal.SizeOf<MOUSEINPUT>());
        if (sent != 1)
        {
            var error = Marshal.GetLastWin32Error();
            Log.Write($"Mouse input failed with Windows error {error}.");
            throw new InvalidOperationException("The pointer did not go through.");
        }
    }

    [DllImport("user32.dll", EntryPoint = "SendInput", SetLastError = true)]
    static extern uint SendMouse(uint nInputs, MOUSEINPUT[] inputs, int cbSize);

    [DllImport("user32.dll", SetLastError = true)]
    static extern bool GetCursorPos(out POINT point);

    [DllImport("user32.dll")]
    static extern nint MonitorFromPoint(POINT point, uint flags);

    [DllImport("user32.dll", CharSet = CharSet.Auto)]
    static extern bool GetMonitorInfo(nint monitor, ref MONITORINFO info);

    [DllImport("user32.dll")]
    static extern int GetSystemMetrics(int index);

    [StructLayout(LayoutKind.Sequential)]
    struct POINT
    {
        public int X;
        public int Y;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct RECT
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct MONITORINFO
    {
        public int cbSize;
        public RECT rcMonitor;
        public RECT rcWork;
        public uint dwFlags;
    }

    [StructLayout(LayoutKind.Explicit, Size = 40)]
    struct MOUSEINPUT
    {
        [FieldOffset(0)] public int type;
        [FieldOffset(8)] public int dx;
        [FieldOffset(12)] public int dy;
        [FieldOffset(16)] public uint mouseData;
        [FieldOffset(20)] public uint dwFlags;
        [FieldOffset(24)] public uint time;
        [FieldOffset(32)] public nint dwExtraInfo;
    }
}

static class Power
{
    const uint TokenAdjustPrivileges = 0x0020;
    const uint TokenQuery = 0x0008;
    const uint PrivilegeEnabled = 0x00000002;

    public static void Sleep()
    {
        EnableShutdownPrivilege();
        if (SetSuspendState(hibernate: false, forceCritical: true, disableWakeEvent: false))
            return;

        var error = Marshal.GetLastWin32Error();
        Log.Write($"SetSuspendState failed with Windows error {error}.");
        throw new InvalidOperationException("Sleep was blocked.");
    }

    static void EnableShutdownPrivilege()
    {
        if (!OpenProcessToken(GetCurrentProcess(), TokenAdjustPrivileges | TokenQuery, out var token))
            return;

        try
        {
            var privileges = new TOKEN_PRIVILEGES { PrivilegeCount = 1 };
            if (!LookupPrivilegeValue(null, "SeShutdownPrivilege", out privileges.Luid))
                return;

            privileges.Attributes = PrivilegeEnabled;
            AdjustTokenPrivileges(token, false, ref privileges, 0, nint.Zero, nint.Zero);
        }
        finally
        {
            CloseHandle(token);
        }
    }

    [DllImport("Powrprof.dll", SetLastError = true)]
    static extern bool SetSuspendState(bool hibernate, bool forceCritical, bool disableWakeEvent);

    [DllImport("kernel32.dll")]
    static extern nint GetCurrentProcess();

    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool CloseHandle(nint handle);

    [DllImport("advapi32.dll", SetLastError = true)]
    static extern bool OpenProcessToken(nint process, uint access, out nint token);

    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    static extern bool LookupPrivilegeValue(string? system, string name, out LUID luid);

    [DllImport("advapi32.dll", SetLastError = true)]
    static extern bool AdjustTokenPrivileges(
        nint token,
        bool disableAll,
        ref TOKEN_PRIVILEGES newState,
        uint bufferLength,
        nint previous,
        nint returnLength);

    [StructLayout(LayoutKind.Sequential)]
    struct LUID
    {
        public uint LowPart;
        public int HighPart;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct TOKEN_PRIVILEGES
    {
        public uint PrivilegeCount;
        public LUID Luid;
        public uint Attributes;
    }
}
