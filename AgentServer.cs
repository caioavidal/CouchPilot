using System.Net;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text.Json;

namespace PcCommand;

static class AgentServer
{
    static readonly string Html = LoadText("index.html");

    public static int Run()
    {
        if (!AgentLock.TryHold())
        {
            Log.Write("The page is already running.");
            return 0;
        }

        var session = CurrentSession();
        if (session == 0)
            Log.Write("This process is in the service session, so keys cannot reach the desktop.");

        var builder = WebApplication.CreateBuilder(new WebApplicationOptions
        {
            Args = [],
            ContentRootPath = App.ExeDir
        });
        builder.WebHost.UseUrls($"http://0.0.0.0:{App.Port}");
        builder.Logging.ClearProviders();
        builder.Logging.SetMinimumLevel(LogLevel.Warning);

        var app = builder.Build();
        app.Use(async (context, next) =>
        {
            context.Response.Headers["Content-Security-Policy"] =
                "default-src 'self'; style-src 'unsafe-inline'; script-src 'self' 'unsafe-inline'; worker-src 'self'; manifest-src 'self'; base-uri 'none'; form-action 'none'";
            context.Response.Headers["X-Content-Type-Options"] = "nosniff";
            context.Response.Headers["Referrer-Policy"] = "no-referrer";
            context.Response.Headers["Cache-Control"] = "no-store";
            await next();
        });

        app.MapGet("/", () => Results.Content(Page(), "text/html; charset=utf-8"));
        app.MapGet("/manifest.webmanifest", Manifest);
        app.MapGet("/sw.js", () => Results.Content(LoadText("sw.js"), "text/javascript; charset=utf-8"));
        app.MapGet("/icon-192.png", () => Results.File(LoadBytes("icon-192.png"), "image/png"));
        app.MapGet("/icon-512.png", () => Results.File(LoadBytes("icon-512.png"), "image/png"));
        app.MapGet("/apple-touch-icon.png", () => Results.File(LoadBytes("apple-touch-icon.png"), "image/png"));
        app.MapGet("/favicon.ico", () => Results.File(LoadBytes("icon-192.png"), "image/png"));
        app.MapGet("/api/status", () => Results.Json(new
        {
            ok = true,
            host = Environment.MachineName,
            lastError = RuntimeState.RecentError()
        }));

        app.MapPost("/api/command", (HttpContext context, CommandBody? body) =>
        {
            if (context.Request.Headers[App.HeaderName] != "1")
                return Results.Json(new { ok = false, error = "Rejected." }, statusCode: 400);

            var action = body?.Action?.Trim().ToLowerInvariant() ?? "";
            if (!Commands.Exists(action))
                return Results.Json(new { ok = false, error = "Unknown command." }, statusCode: 400);

            if (action == "sleep")
            {
                _ = Task.Run(() =>
                {
                    Thread.Sleep(400);
                    try { Commands.Run("sleep"); }
                    catch (Exception ex) { RuntimeState.Fail(Friendly(ex)); }
                });
                return Results.Json(new { ok = true });
            }

            try
            {
                Commands.Run(action);
                return Results.Json(new { ok = true });
            }
            catch (Exception ex)
            {
                var message = Friendly(ex);
                RuntimeState.Fail(message);
                return Results.Json(new { ok = false, error = message }, statusCode: 500);
            }
        });

        app.MapPost("/api/pointer", (HttpContext context, PointerBody? body) =>
        {
            if (context.Request.Headers[App.HeaderName] != "1")
                return Results.Json(new { ok = false, error = "Rejected." }, statusCode: 400);

            var kind = body?.Kind?.Trim().ToLowerInvariant() ?? "";
            try
            {
                switch (kind)
                {
                    case "move":
                        MouseSender.Move(body!.Dx, body.Dy);
                        break;
                    case "left":
                        MouseSender.Click(right: false);
                        break;
                    case "right":
                        MouseSender.Click(right: true);
                        break;
                    default:
                        return Results.Json(new { ok = false, error = "Unknown command." }, statusCode: 400);
                }

                return Results.Json(new { ok = true });
            }
            catch (Exception ex)
            {
                var message = Friendly(ex);
                RuntimeState.Fail(message);
                return Results.Json(new { ok = false, error = message }, statusCode: 500);
            }
        });

        app.Lifetime.ApplicationStarted.Register(NetworkUrls.Publish);
        var stopping = app.Lifetime.ApplicationStopping;
        _ = Task.Run(async () =>
        {
            try
            {
                using var timer = new PeriodicTimer(TimeSpan.FromSeconds(20));
                while (await timer.WaitForNextTickAsync(stopping))
                    NetworkUrls.Publish();
            }
            catch (OperationCanceledException) { /* shutting down */ }
        });

        try
        {
            app.Run();
            return 0;
        }
        catch (Exception ex)
        {
            Log.Write($"Could not listen on port {App.Port}. {ex.Message}");
            return 1;
        }
    }

    static string Friendly(Exception ex) =>
        ex is InvalidOperationException ? ex.Message : "The PC could not run that command.";

    static string Page() =>
        Html.Replace("%%HOST%%", WebUtility.HtmlEncode(HostLabel()), StringComparison.Ordinal);

    static IResult Manifest()
    {
        var json = JsonSerializer.Serialize(new
        {
            id = "/",
            name = "Remote PC Command",
            short_name = HostLabel(),
            start_url = "/",
            scope = "/",
            display = "standalone",
            orientation = "portrait",
            background_color = "#0e0e0e",
            theme_color = "#0e0e0e",
            icons = new object[]
            {
                new { src = "/icon-192.png", sizes = "192x192", type = "image/png", purpose = "any" },
                new { src = "/icon-512.png", sizes = "512x512", type = "image/png", purpose = "any" },
                new { src = "/icon-512.png", sizes = "512x512", type = "image/png", purpose = "maskable" }
            }
        });
        return Results.Content(json, "application/manifest+json; charset=utf-8");
    }

    static string HostLabel()
    {
        var name = Environment.MachineName.Trim();
        return name.Length == 0 ? "Remote PC" : name;
    }

    static string LoadText(string name)
    {
        using var stream = OpenResource(name);
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }

    static byte[] LoadBytes(string name)
    {
        using var stream = OpenResource(name);
        using var buffer = new MemoryStream();
        stream.CopyTo(buffer);
        return buffer.ToArray();
    }

    static Stream OpenResource(string name) =>
        Assembly.GetExecutingAssembly().GetManifestResourceStream(name)
        ?? throw new InvalidOperationException($"The page is missing {name}.");

    static uint CurrentSession()
    {
        return ProcessIdToSessionId((uint)Environment.ProcessId, out var session) ? session : 0;
    }

    [DllImport("kernel32.dll")]
    static extern bool ProcessIdToSessionId(uint processId, out uint sessionId);

    sealed record CommandBody(string? Action);
    sealed record PointerBody(string? Kind, int Dx, int Dy);
}
