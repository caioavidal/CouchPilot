using System.Net;
using System.Net.Sockets;
using System.Text;

namespace CouchPilot;

static class LocalName
{
    public static string Host => Environment.MachineName.Trim();

    public static string Qualified => $"{Host}.local";

    public static string PhoneHost => DnsLabel(Host);

    static string DnsLabel(string value)
    {
        var label = value.ToLowerInvariant();
        if (label.Length is > 0 and <= 63 && label.All(ch => char.IsAsciiLetterOrDigit(ch) || ch == '-'))
            return label;
        return "pc";
    }
}

sealed class LocalNames : IDisposable
{
    static readonly IPAddress Group = IPAddress.Parse("224.0.0.251");
    const int Port = 5353;

    readonly CancellationTokenSource cancel = new();
    readonly Socket socket;
    readonly Thread thread;

    LocalNames(Socket socket)
    {
        this.socket = socket;
        thread = new Thread(Listen) { IsBackground = true, Name = "CouchPilot names" };
        thread.Start();
    }

    public static IDisposable Start()
    {
        try
        {
            var socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
            socket.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ExclusiveAddressUse, false);
            socket.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
            socket.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.MulticastTimeToLive, 255);
            socket.Bind(new IPEndPoint(IPAddress.Any, Port));
            foreach (var address in NetworkUrls.LanAddresses())
            {
                socket.SetSocketOption(
                    SocketOptionLevel.IP,
                    SocketOptionName.AddMembership,
                    new MulticastOption(Group, address));
            }

            var names = new LocalNames(socket);
            Log.Write($"On your phone, open https://{LocalName.PhoneHost}:{App.Port}");
            return names;
        }
        catch (Exception ex)
        {
            Log.Write($"The phone cannot look up {LocalName.Qualified}. {ex.Message}");
            return new NoNames();
        }
    }

    public void Dispose()
    {
        cancel.Cancel();
        try { socket.Close(); } catch { /* already closed */ }
    }

    void Listen()
    {
        var buffer = new byte[900];
        EndPoint remote = new IPEndPoint(IPAddress.Any, 0);
        var announced = DateTime.MinValue;
        while (!cancel.IsCancellationRequested)
        {
            if (DateTime.UtcNow - announced > TimeSpan.FromSeconds(60))
            {
                Announce();
                announced = DateTime.UtcNow;
            }

            try
            {
                socket.ReceiveTimeout = 1000;
                var size = socket.ReceiveFrom(buffer, ref remote);
                if (size >= 12)
                    Answer(buffer.AsSpan(0, size));
            }
            catch (SocketException) { /* timeout or shutdown */ }
            catch (ObjectDisposedException) { return; }
        }
    }

    void Announce() => Send(Response(NetworkUrls.LanAddresses()));

    void Answer(ReadOnlySpan<byte> packet)
    {
        if ((packet[2] & 0x80) != 0)
            return;

        var questions = (packet[4] << 8) | packet[5];
        var index = 12;
        var wanted = false;
        for (var i = 0; i < questions && index < packet.Length; i++)
        {
            if (!TryReadName(packet, ref index, out var name))
                return;
            if (index + 4 > packet.Length)
                return;
            var type = (packet[index] << 8) | packet[index + 1];
            index += 4;
            if (name.Equals(LocalName.Qualified, StringComparison.OrdinalIgnoreCase) && type is 1 or 255)
                wanted = true;
        }

        if (wanted)
            Send(Response(NetworkUrls.LanAddresses()));
    }

    void Send(byte[] packet)
    {
        if (packet.Length == 0)
            return;

        foreach (var address in NetworkUrls.LanAddresses())
        {
            try
            {
                socket.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.MulticastInterface, address.GetAddressBytes());
                socket.SendTo(packet, new IPEndPoint(Group, Port));
            }
            catch (SocketException) { /* this adapter cannot send multicast */ }
            catch (ObjectDisposedException) { return; }
        }
    }

    static byte[] Response(IReadOnlyList<IPAddress> addresses)
    {
        if (addresses.Count == 0)
            return [];

        var name = Encode(LocalName.Qualified);
        var packet = new List<byte> { 0, 0, 0x84, 0x00, 0, 0, (byte)(addresses.Count >> 8), (byte)addresses.Count, 0, 0, 0, 0 };
        foreach (var address in addresses)
        {
            if (address.AddressFamily != AddressFamily.InterNetwork)
                continue;
            packet.AddRange(name);
            packet.AddRange([0, 1, 0x80, 1, 0, 0, 0, 120, 0, 4]);
            packet.AddRange(address.GetAddressBytes());
        }

        return packet.ToArray();
    }

    static byte[] Encode(string host)
    {
        var bytes = new List<byte>();
        foreach (var label in host.Split('.', StringSplitOptions.RemoveEmptyEntries))
        {
            var text = Encoding.ASCII.GetBytes(label);
            bytes.Add((byte)text.Length);
            bytes.AddRange(text);
        }

        bytes.Add(0);
        return bytes.ToArray();
    }

    static bool TryReadName(ReadOnlySpan<byte> packet, ref int index, out string name)
    {
        var labels = new List<string>();
        var cursor = index;
        var advanced = false;
        for (var hop = 0; hop < 16 && cursor < packet.Length; hop++)
        {
            var length = packet[cursor];
            if (length == 0)
            {
                cursor++;
                if (!advanced)
                    index = cursor;
                name = string.Join('.', labels);
                return labels.Count > 0;
            }

            if ((length & 0xC0) == 0xC0)
            {
                if (cursor + 1 >= packet.Length)
                    break;
                if (!advanced)
                    index = cursor + 2;
                advanced = true;
                cursor = ((length & 0x3F) << 8) | packet[cursor + 1];
                continue;
            }

            cursor++;
            if (length > 63 || cursor + length > packet.Length)
                break;
            labels.Add(Encoding.ASCII.GetString(packet.Slice(cursor, length)));
            cursor += length;
            if (!advanced)
                index = cursor;
        }

        name = "";
        return false;
    }

    sealed class NoNames : IDisposable
    {
        public void Dispose() { }
    }
}
