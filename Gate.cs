using System.Net;
using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Http;

namespace CouchPilot;

static class Gate
{
    const string Alphabet = "ABCDEFGHJKLMNPQRSTUVWXYZ23456789";
    const int Length = 8;
    const int FailuresBeforePause = 8;
    const long PauseMs = 60_000;

    static readonly Lock Sync = new();
    static readonly Dictionary<string, Attempt> Attempts = new();
    static string? token;

    public static string Display => Format(Load());

    public static bool Allow(HttpContext context)
    {
        var presented = Normalize(context.Request.Headers[App.HeaderName].ToString());
        var expected = Load();
        var presentedBytes = Encoding.ASCII.GetBytes(presented);
        var expectedBytes = Encoding.ASCII.GetBytes(expected);
        if (presentedBytes.Length == expectedBytes.Length
            && CryptographicOperations.FixedTimeEquals(presentedBytes, expectedBytes))
        {
            Clear(Address(context));
            return true;
        }

        NoteFailure(Address(context));
        return false;
    }

    static string Load()
    {
        if (token is not null)
            return token;

        lock (Sync)
        {
            if (token is not null)
                return token;

            Directory.CreateDirectory(App.DataDir);
            var path = Path.Combine(App.DataDir, "token.txt");
            if (File.Exists(path))
            {
                var existing = Normalize(File.ReadAllText(path));
                if (existing.Length == Length)
                {
                    FileAcl.Protect(path);
                    token = existing;
                    return token;
                }
            }

            var created = Create();
            File.WriteAllText(path, Format(created) + Environment.NewLine);
            FileAcl.Protect(path);
            token = created;
            return token;
        }
    }

    static string Create()
    {
        var bytes = RandomNumberGenerator.GetBytes(Length);
        var chars = new char[Length];
        for (var i = 0; i < Length; i++)
            chars[i] = Alphabet[bytes[i] % Alphabet.Length];
        return new string(chars);
    }

    static string Format(string code) => $"{code[..4]}-{code[4..]}";

    static string Normalize(string? value)
    {
        if (string.IsNullOrEmpty(value))
            return "";

        Span<char> buffer = stackalloc char[value.Length];
        var count = 0;
        foreach (var ch in value)
        {
            var upper = char.ToUpperInvariant(ch);
            if (Alphabet.Contains(upper))
                buffer[count++] = upper;
        }

        return new string(buffer[..count]);
    }

    static string Address(HttpContext context)
    {
        var ip = context.Connection.RemoteIpAddress;
        if (ip is null)
            return "";
        if (ip.IsIPv4MappedToIPv6)
            ip = ip.MapToIPv4();
        return ip.ToString();
    }

    static void Clear(string address)
    {
        lock (Sync)
            Attempts.Remove(address);
    }

    static void NoteFailure(string address)
    {
        lock (Sync)
        {
            var now = Environment.TickCount64;
            if (Attempts.Count > 64)
            {
                foreach (var stale in Attempts.Where(pair => now - pair.Value.Seen > 600_000).Select(pair => pair.Key).ToArray())
                    Attempts.Remove(stale);
            }

            if (!Attempts.TryGetValue(address, out var attempt))
                Attempts[address] = attempt = new Attempt();

            attempt.Seen = now;
            if (now < attempt.QuietUntil)
                return;

            attempt.Count++;
            if (attempt.Count >= FailuresBeforePause)
            {
                attempt.Count = 0;
                attempt.QuietUntil = now + PauseMs;
            }
        }
    }

    sealed class Attempt
    {
        public int Count;
        public long QuietUntil;
        public long Seen;
    }
}
