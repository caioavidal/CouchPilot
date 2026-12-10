using PcCommand;

if (Has("install"))
    return Installer.Install(quiet: Has("--quiet"));

if (Has("uninstall"))
    return Installer.Uninstall(quiet: Has("--quiet"));

if (Has("--help") || Has("-h") || Has("/?"))
{
    Console.WriteLine("""
        Remote PC Command

          PcCommand.exe             Start the page in this Windows session
          PcCommand.exe install     Install the startup service and firewall rule
          PcCommand.exe uninstall   Remove the service and firewall rule

        On your phone, open the address printed at startup.
        """);
    return 0;
}

if (Supervisor.ShouldRunAsService(args))
    return await Supervisor.RunAsync();

return AgentServer.Run();

bool Has(string value) =>
    args.Any(arg => arg.Equals(value, StringComparison.OrdinalIgnoreCase));
