using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Xml;
using System.Xml.Linq;

namespace Ferry.Core.Transport;

public sealed record UsbDevice(int Id, string Udid);

/// <summary>The phone is on the cable but nothing listens on the port: the app is not open.</summary>
public sealed class UsbPortClosedException() : IOException("Ferry is not open on the iPhone.");

/// <summary>
/// Talks to Apple Mobile Device Service, which tunnels TCP over the USB cable.
/// The service comes with iTunes and with the Apple Devices app.
/// </summary>
public sealed class UsbMux(IPEndPoint? endpoint = null)
{
    readonly IPEndPoint _endpoint = endpoint ?? new(IPAddress.Loopback, 27015);

    /// <summary>iPhones on the cable. Throws SocketException when Apple's service is missing.</summary>
    public async Task<IReadOnlyList<UsbDevice>> ListAsync(CancellationToken ct)
    {
        using var stream = await DialAsync(ct);
        var reply = await AskAsync(stream, ct, ("MessageType", "ListDevices"));
        var devices = new List<UsbDevice>();
        foreach (var item in (reply.GetValueOrDefault("DeviceList") as List<object?>) ?? [])
        {
            // Phones reachable through iTunes Wi-Fi sync are listed too, as "Network".
            if (item is Dictionary<string, object?> device
                && device.GetValueOrDefault("Properties") is Dictionary<string, object?> properties
                && properties.GetValueOrDefault("ConnectionType") as string == "USB"
                && device.GetValueOrDefault("DeviceID") is long id)
                devices.Add(new UsbDevice((int)id, properties.GetValueOrDefault("SerialNumber") as string ?? id.ToString()));
        }
        return devices;
    }

    /// <summary>Opens a tunnel to a TCP port on the phone. The stream then carries raw bytes.</summary>
    public async Task<Stream> ConnectAsync(int deviceId, int port, CancellationToken ct)
    {
        var stream = await DialAsync(ct);
        try
        {
            int networkOrder = (ushort)IPAddress.HostToNetworkOrder((short)port);
            var reply = await AskAsync(stream, ct, ("MessageType", "Connect"), ("DeviceID", deviceId), ("PortNumber", networkOrder));
            return (reply.GetValueOrDefault("Number") as long?) switch
            {
                0 => stream,
                3 => throw new UsbPortClosedException(),
                var code => throw new IOException($"Apple's USB service refused the connection (code {code})."),
            };
        }
        catch
        {
            await stream.DisposeAsync();
            throw;
        }
    }

    async Task<NetworkStream> DialAsync(CancellationToken ct)
    {
        var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
        try
        {
            await socket.ConnectAsync(_endpoint, ct);
            return new NetworkStream(socket, ownsSocket: true);
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    static async Task<Dictionary<string, object?>> AskAsync(Stream stream, CancellationToken ct, params (string Key, object Value)[] fields)
    {
        await WriteAsync(stream, 1, fields, ct);
        return await ReadAsync(stream, ct);
    }

    // Header: total length, version 1, type 8 (property list), tag. All little-endian.

    public static async Task WriteAsync(Stream stream, uint tag, (string Key, object Value)[] fields, CancellationToken ct)
    {
        var dict = new XElement("dict",
            new XElement("key", "ClientVersionString"), new XElement("string", "Ferry"),
            new XElement("key", "ProgName"), new XElement("string", "Ferry"));
        foreach (var (key, value) in fields)
            dict.Add(new XElement("key", key), value is XElement element ? element : new XElement(value is int ? "integer" : "string", value));
        var xml = Encoding.UTF8.GetBytes("<?xml version=\"1.0\" encoding=\"UTF-8\"?>\n"
            + new XElement("plist", new XAttribute("version", "1.0"), dict).ToString(SaveOptions.DisableFormatting));

        var packet = new byte[16 + xml.Length];
        BinaryPrimitives.WriteUInt32LittleEndian(packet, (uint)packet.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(packet.AsSpan(4), 1);
        BinaryPrimitives.WriteUInt32LittleEndian(packet.AsSpan(8), 8);
        BinaryPrimitives.WriteUInt32LittleEndian(packet.AsSpan(12), tag);
        xml.CopyTo(packet, 16);
        await stream.WriteAsync(packet, ct);
    }

    public static async Task<Dictionary<string, object?>> ReadAsync(Stream stream, CancellationToken ct)
    {
        var head = new byte[16];
        await stream.ReadExactlyAsync(head, ct);
        uint length = BinaryPrimitives.ReadUInt32LittleEndian(head);
        if (length is < 16 or > 4 * 1024 * 1024) throw new InvalidDataException("Unexpected reply from Apple's USB service.");
        var body = new byte[length - 16];
        await stream.ReadExactlyAsync(body, ct);

        using var reader = XmlReader.Create(new MemoryStream(body), new XmlReaderSettings { DtdProcessing = DtdProcessing.Ignore, XmlResolver = null });
        var root = XDocument.Load(reader).Root?.Elements().FirstOrDefault();
        return Parse(root) as Dictionary<string, object?> ?? throw new InvalidDataException("Unexpected reply from Apple's USB service.");
    }

    static object? Parse(XElement? node) => node?.Name.LocalName switch
    {
        "dict" => node.Elements("key").ToDictionary(k => k.Value, k => Parse(k.ElementsAfterSelf().FirstOrDefault())),
        "array" => node.Elements().Select(Parse).ToList(),
        "integer" => long.Parse(node.Value),
        "true" => true,
        "false" => false,
        "string" => node.Value,
        _ => null,
    };
}
