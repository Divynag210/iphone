using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;

namespace Ferry.Core.Transport;

public sealed record NearbyPhone(string Id, string Name, IPAddress Address, int Port);

/// <summary>
/// Finds iPhones running Ferry on the local network. It asks from a temporary port, so phones
/// answer this PC directly and Windows needs no firewall rule.
/// </summary>
public static class Bonjour
{
    public const string Service = "_ferrylink._tcp.local";
    static readonly IPEndPoint Group = new(IPAddress.Parse("224.0.0.251"), 5353);

    public static async Task<IReadOnlyList<NearbyPhone>> BrowseAsync(TimeSpan window, CancellationToken ct)
    {
        var found = new ConcurrentDictionary<string, NearbyPhone>();
        var query = Query();
        await Task.WhenAll(LocalAddresses().Select(local => AskAsync(local, query, found, window, ct)));
        return [.. found.Values];
    }

    static IEnumerable<IPAddress> LocalAddresses() =>
        from nic in NetworkInterface.GetAllNetworkInterfaces()
        where nic.OperationalStatus == OperationalStatus.Up && nic.SupportsMulticast
        from address in nic.GetIPProperties().UnicastAddresses
        where address.Address.AddressFamily == AddressFamily.InterNetwork
        select address.Address;

    static async Task AskAsync(IPAddress local, byte[] query, ConcurrentDictionary<string, NearbyPhone> found, TimeSpan window, CancellationToken ct)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        stop.CancelAfter(window);
        try
        {
            using var socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
            socket.Bind(new IPEndPoint(local, 0));
            socket.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.MulticastInterface, local.GetAddressBytes());
            await socket.SendToAsync(query, SocketFlags.None, Group, stop.Token);

            var buffer = new byte[9000];
            while (true)
            {
                var packet = await socket.ReceiveFromAsync(buffer, SocketFlags.None, new IPEndPoint(IPAddress.Any, 0), stop.Token);
                if (Parse(buffer.AsSpan(0, packet.ReceivedBytes)) is { } answer)
                {
                    var phone = new NearbyPhone(answer.Id, answer.Name, ((IPEndPoint)packet.RemoteEndPoint).Address, answer.Port);
                    found[phone.Id] = phone;
                }
            }
        }
        catch (OperationCanceledException) { ct.ThrowIfCancellationRequested(); }
        catch (SocketException) { } // This network adapter does not do multicast.
    }

    static byte[] Query()
    {
        var packet = new List<byte> { 0, 0, 0, 0, 0, 1, 0, 0, 0, 0, 0, 0 };
        foreach (var label in Service.Split('.'))
        {
            packet.Add((byte)label.Length);
            packet.AddRange(Encoding.ASCII.GetBytes(label));
        }
        packet.AddRange([0, 0, 12, 0, 1]); // end of name, type PTR, class IN
        return [.. packet];
    }

    public sealed record Answer(string Id, string Name, int Port);

    /// <summary>Reads one DNS answer; null when it is not about a Ferry phone.</summary>
    public static Answer? Parse(ReadOnlySpan<byte> packet)
    {
        try
        {
            int questions = U16(packet, 4), records = U16(packet, 6) + U16(packet, 8) + U16(packet, 10), at = 12;
            for (int i = 0; i < questions; i++) { Name(packet, ref at); at += 4; }

            string? instance = null, id = null, name = null;
            int port = 0;
            for (int i = 0; i < records; i++)
            {
                var owner = Name(packet, ref at);
                int type = U16(packet, at), length = U16(packet, at + 8), data = at + 10;
                at = data + length;
                if (type == 12 && owner.Equals(Service, StringComparison.OrdinalIgnoreCase)) { int p = data; instance = Name(packet, ref p); }
                else if (!owner.EndsWith(Service, StringComparison.OrdinalIgnoreCase)) continue;
                else if (type == 33) port = U16(packet, data + 4);
                else if (type == 16)
                {
                    for (int p = data; p < at; p += packet[p] + 1)
                    {
                        var entry = Encoding.UTF8.GetString(packet.Slice(p + 1, packet[p]));
                        if (entry.StartsWith("id=", StringComparison.Ordinal)) id = entry[3..];
                        else if (entry.StartsWith("name=", StringComparison.Ordinal)) name = entry[5..];
                    }
                }
            }
            return instance is null || id is null ? null : new Answer(id, name ?? "iPhone", port == 0 ? Protocol.Port : port);
        }
        catch (Exception e) when (e is ArgumentException or IndexOutOfRangeException) { return null; }
    }

    static int U16(ReadOnlySpan<byte> packet, int at) => BinaryPrimitives.ReadUInt16BigEndian(packet[at..]);

    static string Name(ReadOnlySpan<byte> packet, ref int at)
    {
        var name = new StringBuilder();
        int p = at, jumps = 0;
        bool jumped = false;
        while (packet[p] != 0)
        {
            if ((packet[p] & 0xC0) == 0xC0)
            {
                if (++jumps > 16) throw new ArgumentException("Looping name.");
                int target = U16(packet, p) & 0x3FFF;
                if (!jumped) at = p + 2;
                jumped = true;
                p = target;
                continue;
            }
            if (name.Length > 0) name.Append('.');
            name.Append(Encoding.UTF8.GetString(packet.Slice(p + 1, packet[p])));
            p += packet[p] + 1;
        }
        if (!jumped) at = p + 1;
        return name.ToString();
    }
}
