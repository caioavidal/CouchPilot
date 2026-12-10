using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Cryptography.X509Certificates;
using System.Security.Principal;

namespace CouchPilot;

static class Installer
{
    public static int Install(bool quiet)
    {
        if (!IsAdmin())
            return Elevate("install");

        var sourceDir = App.ExeDir;
        var destDir = App.InstallDir;
        var destExe = Path.Combine(destDir, "CouchPilot.exe");

        StopExisting();
        DataDir.Ensure(grantUsers: true);
        var pairingCode = Gate.Display;
        RemoveLegacy();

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
        Run("netsh", $"advfirewall firewall delete rule name=\"{App.SetupRule}\"");
        Run("netsh", $"advfirewall firewall delete rule name=\"{App.NameRule}\"");
        var (firewall, firewallText) = Run("netsh",
            $"advfirewall firewall add rule name=\"{App.FirewallRule}\" dir=in action=allow protocol=TCP localport={App.Port} remoteip=localsubnet");
        if (firewall != 0)
            Log.Write($"Firewall rule was not added. {firewallText}");
        Run("netsh",
            $"advfirewall firewall add rule name=\"{App.SetupRule}\" dir=in action=allow protocol=TCP localport={App.SetupPort} remoteip=localsubnet");
        Run("netsh",
            $"advfirewall firewall add rule name=\"{App.NameRule}\" dir=in action=allow protocol=UDP localport=5353 remoteip=localsubnet");

        var (started, startText) = Run("sc.exe", $"start {App.ServiceName}");
        if (started != 0 && started != 1056)
            return Fail(quiet, $"The service did not start. {startText}");

        Thread.Sleep(1200);
        TrustAuthority();
        App.Https = true;
        var urls = NetworkUrls.Current();
        var address = urls.Count == 0
            ? $"No LAN address yet. When this PC is on Wi-Fi, open https://<this-pc>:{App.Port}"
            : string.Join(Environment.NewLine, urls.Select(url => url));
        var setup = urls.Count == 0
            ? $"http://<this-pc>:{App.SetupPort}"
            : string.Join(Environment.NewLine, urls.Select(url => $"http://{new Uri(url).Host}:{App.SetupPort}"));

        var message = $"""
            CouchPilot is installed and will start at boot.

            Pairing code: {pairingCode}

            Enter that code on the phone. Run CouchPilot.exe code to see it again.

            On your phone, join the same Wi-Fi. Trust the certificate once at:

            {setup}

            Then install the app from:

            {address}

            On your phone, open https://{LocalName.PhoneHost}:{App.Port}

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

        RemoveLegacy();
        Run("netsh", $"advfirewall firewall delete rule name=\"{App.FirewallRule}\"");
        Run("netsh", $"advfirewall firewall delete rule name=\"{App.SetupRule}\"");
        Run("netsh", $"advfirewall firewall delete rule name=\"{App.NameRule}\"");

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

        const string message = "CouchPilot was removed. It will no longer start at boot.";
        Console.WriteLine(message);
        if (!quiet)
            MessageBox(nint.Zero, message, App.DisplayName, 0x40);
        return 0;
    }

    static void TrustAuthority()
    {
        var cer = Path.Combine(App.DataDir, "ca.cer");
        var pfx = Path.Combine(App.DataDir, "ca.pfx");
        var passPath = Path.Combine(App.DataDir, "ca.pass");
        for (var attempt = 0; attempt < 10 && !File.Exists(pfx); attempt++)
            Thread.Sleep(300);

        try
        {
            byte[] der;
            if (File.Exists(pfx) && File.Exists(passPath))
            {
                using var loaded = X509CertificateLoader.LoadPkcs12FromFile(
                    pfx,
                    File.ReadAllText(passPath),
                    X509KeyStorageFlags.EphemeralKeySet);
                der = loaded.Export(X509ContentType.Cert);
                File.WriteAllBytes(cer, der);
            }
            else if (File.Exists(cer))
            {
                der = File.ReadAllBytes(cer);
            }
            else
            {
                Log.Write("The certificate was not ready to trust yet.");
                return;
            }

            using var authority = X509CertificateLoader.LoadCertificate(der);
            using var store = new X509Store(StoreName.Root, StoreLocation.LocalMachine);
            store.Open(OpenFlags.ReadWrite);
            store.Add(authority);
            Log.Write("CouchPilot's certificate is trusted on this PC.");
        }
        catch (Exception ex)
        {
            Log.Write($"Could not trust the certificate. {ex.Message}");
        }
    }

    static void StopExisting()
    {
        StopNamedService(App.ServiceName);
        StopNamedService("PcCommand");
        KillProcesses("PcCommand");
        AgentLock.KillHolder();
    }

    static void StopNamedService(string name)
    {
        Run("sc.exe", $"stop {name}");
        for (var i = 0; i < 30; i++)
        {
            var (code, text) = Run("sc.exe", $"query {name}");
            if (code != 0 || text.Contains("STOPPED", StringComparison.OrdinalIgnoreCase))
                break;
            Thread.Sleep(500);
        }
    }

    static void RemoveLegacy()
    {
        Run("sc.exe", "delete PcCommand");
        Run("netsh", "advfirewall firewall delete rule name=\"PC Command\"");
        Run("netsh", "advfirewall firewall delete rule name=\"Remote PC Command\"");
        Run("netsh", "advfirewall firewall delete rule name=\"Remote PC Command Certificate\"");

        var programs = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        var data = Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData);
        RemoveDirectory(Path.Combine(data, "PcCommand"));
        ScheduleRemove(Path.Combine(programs, "PcCommand"));
    }

    static void RemoveDirectory(string path)
    {
        if (!Directory.Exists(path) || SamePath(path, App.DataDir) || SamePath(path, App.InstallDir))
            return;

        try
        {
            Directory.Delete(path, recursive: true);
        }
        catch (Exception ex)
        {
            Log.Write($"Could not delete {path}. {ex.Message}");
        }
    }

    static void ScheduleRemove(string path)
    {
        if (!Directory.Exists(path) || SamePath(path, App.InstallDir))
            return;

        Process.Start(new ProcessStartInfo(
            "cmd.exe",
            $"/c ping 127.0.0.1 -n 3 > nul & rmdir /s /q \"{path}\"")
        {
            CreateNoWindow = true,
            UseShellExecute = false
        });
    }

    static void KillProcesses(string name)
    {
        foreach (var process in Process.GetProcessesByName(name))
        {
            try
            {
                if (process.Id == Environment.ProcessId)
                    continue;
                process.Kill(entireProcessTree: true);
                process.WaitForExit(3000);
            }
            catch
            {
                /* the old page process may already be gone */
            }
            finally
            {
                process.Dispose();
            }
        }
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
