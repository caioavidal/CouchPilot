using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Principal;

namespace PcCommand;

static class Installer
{
    public static int Install(bool quiet)
    {
        if (!IsAdmin())
            return Elevate("install");

        var sourceDir = App.ExeDir;
        var destDir = App.InstallDir;
        var destExe = Path.Combine(destDir, "PcCommand.exe");

        StopExisting();
        DataDir.Ensure(grantUsers: true);

        if (!SamePath(sourceDir, destDir))
        {
            Directory.CreateDirectory(destDir);
            foreach (var file in Directory.GetFiles(sourceDir))
            {
                var name = Path.GetFileName(file);
                if (name.EndsWith(".pdb", StringComparison.OrdinalIgnoreCase)
                    || name.Equals("web.config", StringComparison.OrdinalIgnoreCase)
                    || name.EndsWith(".staticwebassets.endpoints.json", StringComparison.OrdinalIgnoreCase))
                    continue;
                CopyOver(file, Path.Combine(destDir, name));
            }
        }

        var binPath = $"binPath= \"{destExe}\"";
        var (created, createText) = Run("sc.exe",
            $"create {App.ServiceName} {binPath} start= auto DisplayName= \"{App.DisplayName}\"");
        if (created != 0 && created != 1073)
            return Fail(quiet, $"Could not create the service. {createText}");

        var (configured, configText) = Run("sc.exe", $"config {App.ServiceName} {binPath} start= auto DisplayName= \"{App.DisplayName}\"");
        if (configured != 0)
            return Fail(quiet, $"Could not configure the service. {configText}");

        Run("sc.exe", $"description {App.ServiceName} \"Serves a page on this network so a phone can send keyboard shortcuts and sleep this PC.\"");
        Run("sc.exe", $"failure {App.ServiceName} reset= 86400 actions= restart/3000/restart/3000/restart/3000");

        Run("netsh", "advfirewall firewall delete rule name=\"PC Command\"");
        Run("netsh", $"advfirewall firewall delete rule name=\"{App.FirewallRule}\"");
        var (firewall, firewallText) = Run("netsh",
            $"advfirewall firewall add rule name=\"{App.FirewallRule}\" dir=in action=allow protocol=TCP localport={App.Port} remoteip=localsubnet");
        if (firewall != 0)
            Log.Write($"Firewall rule was not added. {firewallText}");

        var (started, startText) = Run("sc.exe", $"start {App.ServiceName}");
        if (started != 0 && started != 1056)
            return Fail(quiet, $"The service did not start. {startText}");

        Thread.Sleep(1200);
        var urls = NetworkUrls.Current();
        var address = urls.Count == 0
            ? $"No LAN address yet. When this PC is on Wi-Fi, open http://<this-pc>:{App.Port}"
            : string.Join(Environment.NewLine, urls.Select(url => url));

        var message = $"""
            Remote PC Command is installed and will start at boot.

            On your phone, join the same Wi-Fi and open:

            {address}

            The page is available while you are signed in to Windows.
            Sleep asks you to tap a second time.
            """;

        Console.WriteLine(message);
        if (!quiet)
            MessageBox(nint.Zero, message, App.DisplayName, 0x40);
        return 0;
    }

    public static int Uninstall(bool quiet)
    {
        if (!IsAdmin())
            return Elevate("uninstall");

        StopExisting();
        var (deleted, deleteText) = Run("sc.exe", $"delete {App.ServiceName}");
        if (deleted != 0 && deleted != 1060)
            return Fail(quiet, $"Could not remove the service. {deleteText}");

        Run("netsh", "advfirewall firewall delete rule name=\"PC Command\"");
        Run("netsh", $"advfirewall firewall delete rule name=\"{App.FirewallRule}\"");

        try
        {
            if (Directory.Exists(App.DataDir))
                Directory.Delete(App.DataDir, recursive: true);
        }
        catch (Exception ex)
        {
            Log.Write($"Could not delete {App.DataDir}. {ex.Message}");
        }

        if (Directory.Exists(App.InstallDir))
        {
            Process.Start(new ProcessStartInfo(
                "cmd.exe",
                $"/c ping 127.0.0.1 -n 3 > nul & rmdir /s /q \"{App.InstallDir}\"")
            {
                CreateNoWindow = true,
                UseShellExecute = false
            });
        }

        const string message = "Remote PC Command was removed. It will no longer start at boot.";
        Console.WriteLine(message);
        if (!quiet)
            MessageBox(nint.Zero, message, App.DisplayName, 0x40);
        return 0;
    }

    static void StopExisting()
    {
        Run("sc.exe", $"stop {App.ServiceName}");
        for (var i = 0; i < 30; i++)
        {
            var (code, text) = Run("sc.exe", $"query {App.ServiceName}");
            if (code != 0 || text.Contains("STOPPED", StringComparison.OrdinalIgnoreCase))
                break;
            Thread.Sleep(500);
        }

        AgentLock.KillHolder();
    }

    static void CopyOver(string source, string dest)
    {
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                File.Copy(source, dest, overwrite: true);
                return;
            }
            catch (IOException) when (attempt < 10)
            {
                Thread.Sleep(300);
            }
        }
    }

    static int Fail(bool quiet, string message)
    {
        Console.Error.WriteLine(message);
        Log.Write(message);
        if (!quiet)
            MessageBox(nint.Zero, message, App.DisplayName, 0x10);
        return 1;
    }

    static int Elevate(string command)
    {
        try
        {
            Process.Start(new ProcessStartInfo(Environment.ProcessPath!)
            {
                UseShellExecute = true,
                Verb = "runas",
                Arguments = command
            });
            return 0;
        }
        catch
        {
            Console.Error.WriteLine("Administrator approval is required.");
            return 1;
        }
    }

    static bool IsAdmin()
    {
        using var identity = WindowsIdentity.GetCurrent();
        return new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);
    }

    static bool SamePath(string left, string right) =>
        string.Equals(
            Path.GetFullPath(left).TrimEnd(Path.DirectorySeparatorChar),
            Path.GetFullPath(right).TrimEnd(Path.DirectorySeparatorChar),
            StringComparison.OrdinalIgnoreCase);

    static (int code, string text) Run(string file, string args)
    {
        using var process = Process.Start(new ProcessStartInfo(file, args)
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        });

        if (process is null)
            return (-1, $"Could not start {file}.");

        var stdout = process.StandardOutput.ReadToEnd();
        var stderr = process.StandardError.ReadToEnd();
        process.WaitForExit();
        return (process.ExitCode, (stdout + stderr).Trim());
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    static extern int MessageBox(nint owner, string text, string caption, uint type);
}
