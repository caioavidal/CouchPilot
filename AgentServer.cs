using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text.Json;

namespace CouchPilot;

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
        var cert = SiteCertificate.TryLoad();
        App.Https = cert is not null;
        var setup = App.Https && PortFree(App.SetupPort);
        builder.WebHost.ConfigureKestrel(options =>
        {
            options.AddServerHeader = false;
            options.Limits.MaxRequestBodySize = 8 * 1024;
            if (cert is not null)
            {
                var chain = new System.Security.Cryptography.X509Certificates.X509Certificate2Collection();
                if (SiteCertificate.Authority is not null)
                    chain.Add(SiteCertificate.Authority);
                options.ListenAnyIP(App.Port, listen => listen.UseHttps(new Microsoft.AspNetCore.Server.Kestrel.Https.HttpsConnectionAdapterOptions
                {
                    ServerCertificate = cert,
                    ServerCertificateChain = chain
                }));
            }
            else
                options.ListenAnyIP(App.Port);

            if (setup)
                options.ListenAnyIP(App.SetupPort);
        });
        builder.Logging.ClearProviders();
        builder.Logging.SetMinimumLevel(LogLevel.Warning);

        var app = builder.Build();
        app.Use(async (context, next) =>
        {
            if (setup && !context.Request.IsHttps)
            {
                context.Response.Headers["Cache-Control"] = "no-store";
                context.Response.Headers["X-Content-Type-Options"] = "nosniff";
                context.Response.Headers["X-Frame-Options"] = "DENY";
                context.Response.Headers["Content-Security-Policy"] = "frame-ancestors 'none'; base-uri 'none'";
                if (context.Request.Path.Equals("/ca.cer", StringComparison.OrdinalIgnoreCase))
                {
                    context.Response.ContentType = "application/x-x509-ca-cert";
                    context.Response.Headers.ContentDisposition = "attachment; filename=\"CouchPilot.cer\"";
                    await context.Response.Body.WriteAsync(SiteCertificate.CaDer);
                    return;
                }

                context.Response.ContentType = "text/html; charset=utf-8";
                await context.Response.WriteAsync(SiteCertificate.SetupPage(context.Request.Host.Host));
                return;
            }

            context.Response.Headers["Content-Security-Policy"] =
                "default-src 'self'; style-src 'unsafe-inline'; script-src 'self' 'unsafe-inline'; worker-src 'self'; manifest-src 'self'; base-uri 'none'; form-action 'none'; frame-ancestors 'none'";
            context.Response.Headers["X-Content-Type-Options"] = "nosniff";
            context.Response.Headers["X-Frame-Options"] = "DENY";
            context.Response.Headers["Referrer-Policy"] = "no-referrer";
            context.Response.Headers["Permissions-Policy"] = "camera=(), microphone=(), geolocation=()";
            context.Response.Headers["Cache-Control"] = "no-store";
            await next();
        });

        IResult? Locked(HttpContext context) =>
            Gate.Allow(context)
                ? null
                : Results.Json(new { ok = false, error = "Locked." }, statusCode: 401);

        app.MapGet("/", () => Results.Content(Html, "text/html; charset=utf-8"));
        app.MapGet("/manifest.webmanifest", Manifest);
        app.MapGet("/sw.js", () => Results.Content(LoadText("sw.js"), "text/javascript; charset=utf-8"));
        app.MapGet("/icon-192.png", () => Results.File(LoadBytes("icon-192.png"), "image/png"));
        app.MapGet("/icon-512.png", () => Results.File(LoadBytes("icon-512.png"), "image/png"));
        app.MapGet("/apple-touch-icon.png", () => Results.File(LoadBytes("apple-touch-icon.png"), "image/png"));
        app.MapGet("/favicon.ico", () => Results.File(LoadBytes("icon-192.png"), "image/png"));
        app.MapGet("/ca.cer", () => SiteCertificate.CaDer.Length == 0
            ? Results.NotFound()
            : Results.File(SiteCertificate.CaDer, "application/x-x509-ca-cert", "CouchPilot.cer"));
        app.MapGet("/api/status", (HttpContext context) =>
        {
            if (Locked(context) is { } deny)
                return deny;

            return Results.Json(new
            {
                ok = true,
                host = Environment.MachineName,
                process = VisibleWindows.ForegroundName(),
                lastError = RuntimeState.RecentError()
            });
        });

        app.MapPost("/api/command", (HttpContext context, CommandBody? body) =>
        {
            if (Locked(context) is { } deny)
                return deny;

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

        app.MapPost("/api/key", (HttpContext context, KeyBody? body) =>
        {
            if (Locked(context) is { } deny)
                return deny;

            try
            {
                if (!Typing.TrySend(body?.Key, body?.Shift == true, body?.Ctrl == true, body?.Alt == true))
                    return Results.Json(new { ok = false, error = "Unknown command." }, statusCode: 400);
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
            if (Locked(context) is { } deny)
                return deny;

            var kind = body?.Kind?.Trim().ToLowerInvariant() ?? "";
            try
            {
                switch (kind)
                {
                    case "move":
                        MouseSender.Move(body!.Dx, body.Dy);
                        break;
                    case "aim":
                        MouseSender.Aim(body!.Yaw, body.Pitch, body.Recenter);
                        break;
                    case "scroll":
                        MouseSender.Scroll(body!.Dx, body.Dy);
                        break;
                    case "left":
                        MouseSender.Click(right: false);
                        break;
                    case "right":
                        MouseSender.Click(right: true);
                        break;
                    case "leftdown":
                        MouseSender.Hold(right: false, down: true);
                        break;
                    case "leftup":
                        MouseSender.Hold(right: false, down: false);
                        break;
                    case "rightdown":
                        MouseSender.Hold(right: true, down: true);
                        break;
                    case "rightup":
                        MouseSender.Hold(right: true, down: false);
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

        app.MapGet("/api/windows", (HttpContext context) =>
        {
            if (Locked(context) is { } deny)
                return deny;

            try
            {
                return Results.Json(new { ok = true, windows = VisibleWindows.List() });
            }
            catch (Exception ex)
            {
                var message = Friendly(ex);
                RuntimeState.Fail(message);
                return Results.Json(new { ok = false, error = message }, statusCode: 500);
            }
        });

        app.MapPost("/api/windows", (HttpContext context, WindowBody? body) =>
        {
            if (Locked(context) is { } deny)
                return deny;

            var action = body?.Action?.Trim().ToLowerInvariant() ?? "";
            if (action is not ("focus" or "close" or "force"))
                return Results.Json(new { ok = false, error = "Unknown command." }, statusCode: 400);

            try
            {
                VisibleWindows.Act(body?.Id, action);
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
            using var names = LocalNames.Start();
            app.Run();
            return 0;
        }
        catch (Exception ex)
        {
            Log.Write($"Could not listen on port {App.Port}. {ex.Message}");
            return 1;
        }
    }

    static bool PortFree(int port)
    {
        try
        {
            using var listener = new TcpListener(IPAddress.Any, port);
            listener.Start();
            listener.Stop();
            return true;
        }
        catch
        {
            Log.Write($"Port {port} is already in use, so the certificate page was not started.");
            return false;
        }
    }

    static string Friendly(Exception ex) =>
        ex is InvalidOperationException ? ex.Message : "The PC could not run that command.";

    static IResult Manifest()
    {
        var json = JsonSerializer.Serialize(new
        {
            id = "/",
            name = "CouchPilot",
            short_name = "CouchPilot",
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
    sealed record KeyBody(string? Key, bool? Shift, bool? Ctrl, bool? Alt);
    sealed record PointerBody(string? Kind, int Dx, int Dy, double Yaw = 0, double Pitch = 0, bool Recenter = false);
    sealed record WindowBody(string? Id, string? Action);
}
