using Microsoft.Extensions.Hosting.WindowsServices;

namespace CouchPilot;

static class Supervisor
{
    public static bool ShouldRunAsService(string[] args) =>
        !args.Any(arg => arg.Equals("--agent", StringComparison.OrdinalIgnoreCase))
        && WindowsServiceHelpers.IsWindowsService();

    public static async Task<int> RunAsync()
    {
        var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings
        {
            ContentRootPath = App.ExeDir,
            Args = []
        });
        builder.Services.AddWindowsService(options => options.ServiceName = App.ServiceName);
        builder.Services.AddHostedService<SupervisorWorker>();
        builder.Logging.SetMinimumLevel(LogLevel.Warning);
        await builder.Build().RunAsync();
        return 0;
    }
}

sealed class SupervisorWorker : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var exe = Environment.ProcessPath;
        if (string.IsNullOrWhiteSpace(exe))
        {
            Log.Write("Could not find this program's path.");
            return;
        }

        DataDir.Ensure(grantUsers: true);
        Log.Write("Service started.");

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                if (!AgentLock.IsHeld())
                {
                    var started = SessionLauncher.TryStart(exe, "--agent", out var error, out var pid);
                    Log.Write(started
                        ? $"Page started in the signed-in session (pid {pid})."
                        : error);
                }
            }
            catch (Exception ex)
            {
                Log.Write(ex.Message);
            }

            try
            {
                await Task.Delay(TimeSpan.FromSeconds(3), stoppingToken);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }

    public override Task StopAsync(CancellationToken cancellationToken)
    {
        AgentLock.KillHolder();
        Log.Write("Service stopped.");
        return base.StopAsync(cancellationToken);
    }
}
