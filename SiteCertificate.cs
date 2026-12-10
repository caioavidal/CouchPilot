using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace CouchPilot;

static class SiteCertificate
{
    public static byte[] CaDer { get; private set; } = [];
    public static X509Certificate2? Authority { get; private set; }

    public static X509Certificate2? TryLoad()
    {
        try
        {
            Directory.CreateDirectory(App.DataDir);
            var ca = LoadOrCreateCa();
            CaDer = ca.Export(X509ContentType.Cert);
            Authority = X509CertificateLoader.LoadCertificate(CaDer);
            var leaf = LoadOrCreateLeaf(ca, ServerNames());
            if (!leaf.HasPrivateKey)
                throw new InvalidOperationException("The certificate has no private key.");
            return leaf;
        }
        catch (Exception ex)
        {
            Log.Write($"HTTPS is unavailable. {ex.Message}");
            CaDer = [];
            Authority = null;
            return null;
        }
    }

    public static string SetupPage(string host)
    {
        if (!IsHost(host))
            host = "127.0.0.1";

        var app = $"https://{host}:{App.Port}/";
        var phone = LocalName.PhoneHost;
        var localLink = IsHost(phone)
            ? $"<p>On the phone, open <a href=\"https://{phone}:{App.Port}/\">{phone}</a>.</p>"
            : "";
        return $$"""
            <!DOCTYPE html>
            <html lang="en">
            <head>
              <meta charset="utf-8">
              <meta name="viewport" content="width=device-width, initial-scale=1">
              <meta name="theme-color" content="#0e0e0e">
              <title>Install CouchPilot</title>
              <style>
                body { margin: 0; min-height: 100dvh; background: #111; color: #f3f3f3; font: 500 1.05rem/1.45 system-ui, sans-serif; }
                main { max-width: 26rem; margin: 0 auto; padding: 1.6rem 1.15rem 2rem; }
                h1 { font-size: 1.35rem; font-weight: 600; letter-spacing: -0.02em; }
                a { color: #8ed7a8; }
                ol { padding-left: 1.2rem; }
                li { margin: 0.85rem 0; }
              </style>
            </head>
            <body>
              <main>
                <h1>Install CouchPilot</h1>
                <p>Chrome can install CouchPilot after this phone trusts this PC.</p>
                {{localLink}}
                <ol>
                  <li><a href="/ca.cer">Download the certificate</a>, then install it as a CA certificate. On Android, open the downloaded file, or use Settings, Security, Install a certificate, CA certificate.</li>
                  <li>Close Chrome and open it again.</li>
                  <li>Open <a href="{{app}}">the remote</a>. In the Chrome menu, choose Install app.</li>
                </ol>
              </main>
            </body>
            </html>
            """;
    }

    static bool IsHost(string host) =>
        host.Length is > 0 and <= 253
        && host.All(ch => char.IsAsciiLetterOrDigit(ch) || ch is '.' or '-' or ':' or '[' or ']');

    static X509Certificate2 LoadOrCreateCa()
    {
        var pfx = Path.Combine(App.DataDir, "ca.pfx");
        var passPath = Path.Combine(App.DataDir, "ca.pass");
        if (File.Exists(pfx) && File.Exists(passPath))
        {
            FileAcl.Protect(pfx);
            FileAcl.Protect(passPath);
            var loaded = LoadPfx(File.ReadAllBytes(pfx), File.ReadAllText(passPath));
            if (loaded.HasPrivateKey && loaded.NotAfter > DateTime.UtcNow.AddDays(30))
                return loaded;
            loaded.Dispose();
        }

        using var key = RSA.Create(2048);
        var request = new CertificateRequest("CN=CouchPilot", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(
            X509KeyUsageFlags.KeyCertSign | X509KeyUsageFlags.CrlSign, true));
        request.CertificateExtensions.Add(new X509SubjectKeyIdentifierExtension(request.PublicKey, false));

        var signed = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddYears(10));
        var password = Convert.ToHexString(RandomNumberGenerator.GetBytes(16));
        var exported = signed.Export(X509ContentType.Pfx, password);
        File.WriteAllText(passPath, password);
        File.WriteAllBytes(pfx, exported);
        FileAcl.Protect(pfx);
        FileAcl.Protect(passPath);
        return LoadPfx(exported, password);
    }

    static X509Certificate2 LoadOrCreateLeaf(X509Certificate2 ca, string[] names)
    {
        var pfx = Path.Combine(App.DataDir, "server.pfx");
        var passPath = Path.Combine(App.DataDir, "server.pass");
        var namesPath = Path.Combine(App.DataDir, "server.names");
        var expected = "v5\n" + string.Join('\n', names);
        if (File.Exists(pfx) && File.Exists(passPath) && File.Exists(namesPath)
            && File.ReadAllText(namesPath) == expected)
        {
            FileAcl.Protect(pfx);
            FileAcl.Protect(passPath);
            var loaded = LoadPfx(File.ReadAllBytes(pfx), File.ReadAllText(passPath));
            if (loaded.HasPrivateKey && loaded.NotAfter > DateTime.UtcNow.AddDays(14))
                return loaded;
            loaded.Dispose();
        }

        using var key = RSA.Create(2048);
        var request = new CertificateRequest(
            $"CN={Environment.MachineName}",
            key,
            HashAlgorithmName.SHA256,
            RSASignaturePadding.Pkcs1);
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(
            X509KeyUsageFlags.DigitalSignature | X509KeyUsageFlags.KeyEncipherment, true));
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(
            new OidCollection { new Oid("1.3.6.1.5.5.7.3.1") }, false));

        var san = new SubjectAlternativeNameBuilder();
        foreach (var name in names)
        {
            if (IPAddress.TryParse(name, out var ip))
                san.AddIpAddress(ip);
            else
                san.AddDnsName(name);
        }
        request.CertificateExtensions.Add(san.Build());
        request.CertificateExtensions.Add(
            X509AuthorityKeyIdentifierExtension.CreateFromCertificate(ca, includeKeyIdentifier: true, includeIssuerAndSerial: false));

        var serial = RandomNumberGenerator.GetBytes(16);
        serial[0] &= 0x7F;
        if (serial.All(b => b == 0))
            serial[0] = 1;

        using var issued = request.Create(ca, DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddYears(2), serial);
        using var paired = issued.CopyWithPrivateKey(key);
        var password = Convert.ToHexString(RandomNumberGenerator.GetBytes(16));
        var exported = paired.Export(X509ContentType.Pfx, password);
        File.WriteAllText(passPath, password);
        File.WriteAllText(namesPath, expected);
        File.WriteAllBytes(pfx, exported);
        FileAcl.Protect(pfx);
        FileAcl.Protect(passPath);
        return LoadPfx(exported, password);
    }

    static X509Certificate2 LoadPfx(byte[] pfx, string password) =>
        X509CertificateLoader.LoadPkcs12(
            pfx,
            password,
            X509KeyStorageFlags.Exportable | X509KeyStorageFlags.PersistKeySet | X509KeyStorageFlags.UserKeySet);

    static string[] ServerNames()
    {
        var names = new SortedSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "localhost",
            "127.0.0.1"
        };

        var host = LocalName.Host;
        if (host.Length > 0)
        {
            names.Add(host);
            names.Add(LocalName.Qualified);
        }

        foreach (var url in NetworkUrls.Current())
            names.Add(new Uri(url).Host);

        return names.ToArray();
    }
}
