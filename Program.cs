using CouchPilot;

if (Has("install"))
    return Installer.Install(quiet: Has("--quiet"));

if (Has("uninstall"))
    return Installer.Uninstall(quiet: Has("--quiet"));

if (Has("code"))
{
    Console.WriteLine(Gate.Display);
    return 0;
}

if (Has("--help") || Has("-h") || Has("/?"))
{
    Console.WriteLine("""
        CouchPilot

          CouchPilot.exe             Start the page in this Windows session
          CouchPilot.exe install     Install the startup service and firewall rule
          CouchPilot.exe uninstall   Remove the service and firewall rule
          CouchPilot.exe code        Print the pairing code

        On your phone, open the address printed at startup and enter the pairing code.
        """);
    return 0;
}

if (Supervisor.ShouldRunAsService(args))
    return await Supervisor.RunAsync();

return AgentServer.Run();

bool Has(string value) =>
    args.Any(arg => arg.Equals(value, StringComparison.OrdinalIgnoreCase));
