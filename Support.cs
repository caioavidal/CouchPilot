using System.Diagnostics;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Principal;

namespace CouchPilot;

static class App
{
    public const int Port = 8777;
    public const int SetupPort = 8780;
    public const string DisplayName = "CouchPilot";
    public const string ServiceName = "CouchPilot";
    public const string FirewallRule = "CouchPilot";
    public const string SetupRule = "CouchPilot Certificate";
    public const string NameRule = "CouchPilot Name";
    public const string HeaderName = "X-CouchPilot";

    public static bool Https { get; set; }

    public static string InstallDir =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "CouchPilot");

    public static string DataDir =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "CouchPilot");

    public static string LockFile => Path.Combine(DataDir, "agent.lock");
    public static string UrlFile => Path.Combine(DataDir, "url.txt");
    public static string LogFile => Path.Combine(DataDir, "log.txt");

    public static string ExeDir =>
        Path.GetDirectoryName(Environment.ProcessPath) ?? AppContext.BaseDirectory;
}

static class Log
{
    static readonly Lock Gate = new();
    static string? last;

    public static void Write(string message)
    {
        lock (Gate)
        {
            if (message == last)
                return;
            last = message;

            var line = $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} {message}";
            try { Console.WriteLine(line); } catch { /* service process has no console */ }

            try
            {
                Directory.CreateDirectory(App.DataDir);
                var path = App.LogFile;
                if (File.Exists(path) && new FileInfo(path).Length > 200_000)
                {
                    var text = File.ReadAllText(path);
                    var keep = text.Length > 100_000 ? text[^100_000..] : text;
                    File.WriteAllText(path, keep);
                }

                File.AppendAllText(path, line + Environment.NewLine);
            }
            catch { /* logging must not take down the agent */ }
        }
    }
}

static class DataDir
{
    public static void Ensure(bool grantUsers)
    {
        Directory.CreateDirectory(App.DataDir);
        if (!grantUsers)
            return;

        try
        {
            // The signed-in account can write. The Users group (S-1-5-32-545) must not.
            var sid = InteractiveUser.Sid();
            if (string.IsNullOrEmpty(sid) || !RunIcacls($"\"{App.DataDir}\" /grant *{sid}:(OI)(CI)M"))
                return;
            RunIcacls($"\"{App.DataDir}\" /remove:g *S-1-5-32-545");
        }
        catch (Exception ex)
        {
            Log.Write($"Could not limit the data folder to the signed-in account. {ex.Message}");
        }
    }

    static bool RunIcacls(string arguments)
    {
        using var process = Process.Start(new ProcessStartInfo("icacls", arguments)
        {
            CreateNoWindow = true,
            UseShellExecute = false
        });
        return process is not null && process.WaitForExit(5000) && process.ExitCode == 0;
    }
}

static class InteractiveUser
{
    public static string? Sid()
    {
        using var current = WindowsIdentity.GetCurrent();
        if (!string.Equals(current.User?.Value, "S-1-5-18", StringComparison.Ordinal))
            return current.User?.Value;

        var session = WTSGetActiveConsoleSessionId();
        if (session is 0 or 0xFFFFFFFF)
            return null;
        if (!WTSQueryUserToken(session, out var token))
            return null;

        try
        {
            using var identity = new WindowsIdentity(token);
            return identity.User?.Value;
        }
        finally
        {
            CloseHandle(token);
        }
    }

    [DllImport("kernel32.dll")]
    static extern uint WTSGetActiveConsoleSessionId();

    [DllImport("wtsapi32.dll", SetLastError = true)]
    static extern bool WTSQueryUserToken(uint sessionId, out nint token);

    [DllImport("kernel32.dll")]
    static extern bool CloseHandle(nint handle);
}

static class FileAcl
{
    public static void Protect(string path)
    {
        try
        {
            // SYSTEM, Administrators, and this account. No access for other local accounts.
            var user = InteractiveUser.Sid();
            var grant = "*S-1-5-18:F *S-1-5-32-544:F";
            if (!string.IsNullOrEmpty(user) && !string.Equals(user, "S-1-5-18", StringComparison.Ordinal))
                grant += $" *{user}:M";

            using var process = Process.Start(new ProcessStartInfo(
                "icacls",
                $"\"{path}\" /inheritance:r /grant:r {grant}")
            {
                CreateNoWindow = true,
                UseShellExecute = false
            });
            if (process is null || !process.WaitForExit(5000) || process.ExitCode != 0)
                Log.Write($"Could not lock down {Path.GetFileName(path)}.");
        }
        catch (Exception ex)
        {
            Log.Write($"Could not lock down {Path.GetFileName(path)}. {ex.Message}");
        }
    }
}

static class AgentLock
{
    static FileStream? held;

    public static bool TryHold()
    {
        Directory.CreateDirectory(App.DataDir);
        try
        {
            var stream = new FileStream(
                App.LockFile,
                FileMode.Create,
                FileAccess.ReadWrite,
                FileShare.Read);
            var bytes = System.Text.Encoding.ASCII.GetBytes(Environment.ProcessId.ToString());
            stream.Write(bytes, 0, bytes.Length);
            stream.Flush();
            held = stream;
            return true;
        }
        catch (IOException)
        {
            return false;
        }
    }

    public static bool IsHeld()
    {
        if (!File.Exists(App.LockFile))
            return false;

        try
        {
            using var probe = new FileStream(
                App.LockFile,
                FileMode.Open,
                FileAccess.ReadWrite,
                FileShare.None);
            return false;
        }
        catch (IOException)
        {
            return true;
        }
        catch (UnauthorizedAccessException)
        {
            return true;
        }
    }

    public static void KillHolder()
    {
        if (!File.Exists(App.LockFile))
            return;

        string text;
        try
        {
            using var stream = new FileStream(App.LockFile, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            using var reader = new StreamReader(stream);
            text = reader.ReadToEnd().Trim();
        }
        catch
        {
            return;
        }

        if (!int.TryParse(text, out var pid) || pid == Environment.ProcessId)
            return;

        try
        {
            using var process = Process.GetProcessById(pid);
            if (!process.ProcessName.Contains("CouchPilot", StringComparison.OrdinalIgnoreCase)
                && !process.ProcessName.Contains("PcCommand", StringComparison.OrdinalIgnoreCase))
                return;
            process.Kill(entireProcessTree: true);
            process.WaitForExit(3000);
        }
        catch (ArgumentException) { /* already gone */ }
        catch (Exception ex)
        {
            Log.Write($"Could not stop the page process. {ex.Message}");
        }
    }
}

static class NetworkUrls
{
    public static IReadOnlyList<IPAddress> LanAddresses()
    {
        var found = new List<Candidate>();
        foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (nic.OperationalStatus != OperationalStatus.Up)
                continue;
            if (nic.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel)
                continue;

            var rank = nic.NetworkInterfaceType switch
            {
                NetworkInterfaceType.Wireless80211 => 0,
                NetworkInterfaceType.Ethernet => 1,
                _ => 2
            };

            foreach (var address in nic.GetIPProperties().UnicastAddresses)
            {
                if (!IsLanAddress(address.Address))
                    continue;
                found.Add(new Candidate(rank, IsVirtual(nic), address.Address));
            }
        }

        var physical = found.Where(item => !item.Virtual).ToArray();
        var chosen = physical.Length > 0 ? physical : found.ToArray();
        return chosen
            .OrderBy(item => item.Rank)
            .ThenBy(item => item.Address.ToString(), StringComparer.Ordinal)
            .Select(item => item.Address)
            .Distinct()
            .ToArray();
    }

    public static IReadOnlyList<string> Current()
    {
        var scheme = App.Https ? "https" : "http";
        return LanAddresses()
            .Select(address => $"{scheme}://{address}:{App.Port}")
            .ToArray();
    }

    static bool IsLanAddress(IPAddress address)
    {
        if (address.AddressFamily != AddressFamily.InterNetwork || IPAddress.IsLoopback(address))
            return false;
        var bytes = address.GetAddressBytes();
        return !(bytes[0] == 169 && bytes[1] == 254);
    }

    static bool IsVirtual(NetworkInterface nic)
    {
        var text = $"{nic.Name} {nic.Description}";
        string[] markers =
        [
            "vEthernet", "Hyper-V", "Virtual", "WSL", "ZeroTier", "Tailscale",
            "VPN", "Bluetooth", "VMware", "VirtualBox", "Loopback"
        ];
        return markers.Any(marker => text.Contains(marker, StringComparison.OrdinalIgnoreCase));
    }

    readonly record struct Candidate(int Rank, bool Virtual, IPAddress Address);

    public static void Publish()
    {
        var urls = Current();
        var lines = urls.Count == 0
            ? new[] { $"Waiting for a network. The page will be https://<this-pc>:{App.Port}" }
            : urls.ToArray();

        try
        {
            Directory.CreateDirectory(App.DataDir);
            File.WriteAllLines(App.UrlFile, lines);
        }
        catch (Exception ex)
        {
            Log.Write($"Could not write {App.UrlFile}. {ex.Message}");
        }

        Log.Write(urls.Count == 0
            ? $"Page is on port {App.Port}, but this PC has no LAN address yet."
            : "Open on your phone: " + string.Join("  ", urls));

        if (App.Https && urls.Count > 0)
        {
            var setup = string.Join("  ", urls.Select(url => $"http://{new Uri(url).Host}:{App.SetupPort}"));
            Log.Write("Trust the certificate once, then install the app: " + setup);
        }
    }
}

static class RuntimeState
{
    static readonly Lock Gate = new();
    static string? error;
    static long errorAt;

    public static void Fail(string message)
    {
        lock (Gate)
        {
            error = message;
            errorAt = Environment.TickCount64;
        }
        Log.Write(message);
    }

    public static string? RecentError()
    {
        lock (Gate)
        {
            if (error is null || Environment.TickCount64 - errorAt > 10_000)
                return null;
            return error;
        }
    }
}
