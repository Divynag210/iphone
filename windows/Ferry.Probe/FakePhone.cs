using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using System.Xml.Linq;
using Ferry.Core;
using Ferry.Core.Transport;
using Ferry.Core.Wire;

namespace Ferry.Probe;

/// <summary>
/// Speaks the phone's half of the protocol with made-up photos, so the Windows side can be
/// tested and designed without an iPhone.
/// </summary>
public sealed class FakePhone : IAsyncDisposable
{
    public sealed record Item(string Name, byte[] Data, double Created);
    sealed record Request(string Op, string? Id, int Px, int Offset, int Limit, string? Path, string? From, string? Part, bool Jpeg,
        string? Upload, string? Name, long Size, double Modified, bool Photos);

    readonly TcpListener _listener;
    readonly CancellationTokenSource _stop = new();
    readonly ConcurrentDictionary<TcpClient, bool> _clients = new();
    readonly ConcurrentDictionary<string, MemoryStream> _uploads = new();
    readonly int _photoBytes;

    public Peer Me { get; } = new(Guid.NewGuid().ToString("N"), "iPhone");
    public ConcurrentDictionary<string, byte[]> Keys { get; } = new();
    public Func<string, Peer, Task<bool>> Allow { get; set; } = (_, _) => Task.FromResult(true);
    public List<PhoneAsset> Photos { get; } = [];
    public ConcurrentDictionary<string, Item> Files { get; } = new();
    public ConcurrentDictionary<string, Item> Outbox { get; } = new();
    public ConcurrentQueue<long> ReadOffsets { get; } = new();
    /// <summary>Slows file data down, per chunk. Tests use it to interrupt a transfer half-way.</summary>
    /// <summary>Not null while this phone still has to ask whether photos may be seen. The answer takes as long as the task.</summary>
    public Func<Task>? AskForPhotos { get; set; }
    public Func<Task> Pace { get; set; } = () => Task.CompletedTask;

    public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;

    public FakePhone(int port = 0, int photos = 0, int photoBytes = 2_000_000)
    {
        _photoBytes = photoBytes;
        var random = new Random(7);
        var taken = new DateTimeOffset(2026, 12, 28, 17, 40, 0, TimeSpan.Zero);
        for (int i = 0; i < photos; i++)
        {
            var kind = random.Next(10) switch { 0 or 1 => "video", 2 or 3 or 4 => "live", _ => "photo" };
            Photos.Add(new PhoneAsset($"asset-{i}", kind, taken.ToUnixTimeSeconds(), 4032, 3024, kind == "video" ? random.Next(5, 200) : 0));
            taken -= random.Next(12) == 0 ? TimeSpan.FromDays(random.Next(1, 16)) : TimeSpan.FromMinutes(random.Next(1, 40));
        }
        _listener = new TcpListener(IPAddress.Loopback, port);
        _listener.Start();
        _ = AcceptAsync();
    }

    public Item Photo(string id, bool jpeg = false)
    {
        int n = int.Parse(id[6..]);
        var asset = Photos[n];
        var data = new byte[_photoBytes + n * 1000];
        new Random(n).NextBytes(data);
        return new Item($"IMG_{4000 - n:D4}." + (asset.Kind == "video" ? "MOV" : jpeg ? "JPG" : "HEIC"), data, asset.Taken);
    }

    /// <summary>What happens when the Wi-Fi drops or the cable is pulled.</summary>
    public void DropConnections()
    {
        foreach (var client in _clients.Keys) client.Close();
    }

    async Task AcceptAsync()
    {
        try
        {
            while (true)
            {
                var client = await _listener.AcceptTcpClientAsync(_stop.Token);
                client.NoDelay = true;
                _clients[client] = true;
                _ = Task.Run(async () =>
                {
                    try { await ServeAsync(client.GetStream(), _stop.Token); }
                    catch (Exception) { } // The PC hung up, or a test pulled the plug.
                    finally { _clients.TryRemove(client, out _); client.Dispose(); }
                });
            }
        }
        catch (OperationCanceledException) { }
        catch (SocketException) { }
    }

    async Task ServeAsync(Stream stream, CancellationToken ct)
    {
        var link = await Handshake.AcceptAsync(stream, Me, Keys.GetValueOrDefault, (code, pc) => Allow(code, pc), ct);
        Keys[link.Peer.Id] = link.PairKey;
        using var channel = link.Channel;
        Item? opened = null;
        while (true)
        {
            var frame = await channel.ReceiveAsync(ct);
            var ask = JsonSerializer.Deserialize<Request>(frame.Payload.Span, SecureChannel.Json)!;
            switch (ask.Op)
            {
                case "info":
                    await channel.SendJsonAsync(new PhoneInfo
                    {
                        Name = Me.Name, Model = "iPhone 12", System = "iOS 18.5", Battery = 0.82, Charging = true, FreeBytes = 41_000_000_000,
                        TotalBytes = 128_000_000_000, PhotoAccess = AskForPhotos is null ? "full" : "ask", Addresses = ["127.0.0.1"], AppVersion = "1.0.0",
                    }, ct);
                    break;
                case "photos":
                    if (AskForPhotos is { } answer) { await answer(); AskForPhotos = null; }
                    await channel.SendJsonAsync(new PhotoPage(Photos.Count, [.. Photos.Skip(ask.Offset).Take(ask.Limit)]), ct);
                    break;
                case "thumb":
                    await channel.SendAsync(FrameKind.Data, DemoPicture.Bitmap(int.Parse(ask.Id![6..]), Math.Min(ask.Px, 200)), ct);
                    break;
                case "files":
                    await channel.SendJsonAsync(new PhoneFolder(List(ask.Path ?? "")), ct);
                    break;
                case "open":
                    opened = ask.From switch
                    {
                        "photo" => Photo(ask.Id!, ask.Jpeg),
                        "file" => Files.GetValueOrDefault(ask.Path!),
                        _ => Outbox.GetValueOrDefault(ask.Id!),
                    };
                    if (opened is null) await channel.SendJsonAsync(new { ok = false, code = "notfound", error = "That item is no longer on the iPhone." }, ct);
                    else await channel.SendJsonAsync(new OpenedFile(opened.Name, opened.Data.Length, opened.Created, opened.Created), ct);
                    break;
                case "read":
                    ReadOffsets.Enqueue(ask.Offset);
                    for (int at = ask.Offset; at < opened!.Data.Length; at += SecureChannel.ChunkSize)
                    {
                        await channel.SendAsync(FrameKind.Data, opened.Data.AsMemory(at, Math.Min(SecureChannel.ChunkSize, opened.Data.Length - at)), ct);
                        await Pace();
                    }
                    await channel.SendEndAsync(opened.Data.Length, ct);
                    break;
                case "write":
                    var part = _uploads.GetOrAdd(ask.Upload!, _ => new MemoryStream());
                    await channel.SendJsonAsync(new { offset = part.Length }, ct);
                    while ((frame = await channel.ReceiveAsync(ct)).Kind == FrameKind.Data)
                    {
                        part.Write(frame.Payload.Span);
                        await Pace();
                    }
                    var key = string.IsNullOrEmpty(ask.Path) ? ask.Name! : $"{ask.Path}/{ask.Name}";
                    Files[key] = new Item(ask.Name!, part.ToArray(), ask.Modified);
                    await channel.SendJsonAsync(new SavedFile(ask.Photos ? "photos" : "files", ask.Name!), ct);
                    break;
                case "done":
                    Outbox.TryRemove(ask.Id!, out _);
                    await channel.SendJsonAsync(new { ok = true }, ct);
                    break;
                case "events":
                    await EventsAsync(channel, ct);
                    return;
            }
        }
    }

    PhoneFile[] List(string path)
    {
        var prefix = path.Length == 0 ? "" : path + "/";
        return [.. Files.Where(f => f.Key.StartsWith(prefix, StringComparison.Ordinal))
            .GroupBy(f => f.Key[prefix.Length..].Split('/')[0])
            .Select(g => g.Any(f => f.Key == prefix + g.Key)
                ? new PhoneFile(g.Key, false, g.First().Value.Data.Length, g.First().Value.Created)
                : new PhoneFile(g.Key, true, 0, g.Max(f => f.Value.Created)))
            .OrderByDescending(f => f.Folder).ThenBy(f => f.Name)];
    }

    async Task EventsAsync(SecureChannel channel, CancellationToken ct)
    {
        using var over = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var pings = Task.Run(async () =>
        {
            try { while (true) await channel.ReceiveAsync(over.Token); }
            finally { over.Cancel(); }
        }, ct);
        string sent = "";
        while (true)
        {
            var waiting = Outbox.Select(o => new OutboxItem(o.Key, o.Value.Name, o.Value.Data.Length)).ToArray();
            var key = string.Join(',', waiting.Select(w => w.Id));
            if (key != sent) await channel.SendJsonAsync(new { @event = "outbox", items = waiting }, over.Token);
            sent = key;
            await channel.SendJsonAsync(new { @event = "ping", battery = 0.82, charging = true }, over.Token);
            await Task.Delay(500, over.Token);
        }
    }

    public ValueTask DisposeAsync()
    {
        _stop.Cancel();
        _listener.Stop();
        DropConnections();
        return ValueTask.CompletedTask;
    }
}

/// <summary>Plays Apple Mobile Device Service: a cable that tests can plug and unplug.</summary>
public sealed class FakeUsbMux : IDisposable
{
    readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    readonly ConcurrentDictionary<TcpClient, bool> _tunnels = new();
    readonly int _phonePort;

    public bool Plugged { get; set; } = true;
    public bool AppOpen { get; set; } = true;
    public IPEndPoint Endpoint => (IPEndPoint)_listener.LocalEndpoint;

    public FakeUsbMux(int phonePort)
    {
        _phonePort = phonePort;
        _listener.Start();
        _ = AcceptAsync();
    }

    public void Unplug()
    {
        Plugged = false;
        foreach (var tunnel in _tunnels.Keys) tunnel.Close();
    }

    async Task AcceptAsync()
    {
        try
        {
            while (true)
            {
                var client = await _listener.AcceptTcpClientAsync();
                _ = Task.Run(async () => { try { await ServeAsync(client); } catch (Exception) { } finally { client.Dispose(); } });
            }
        }
        catch (Exception e) when (e is SocketException or ObjectDisposedException) { }
    }

    async Task ServeAsync(TcpClient client)
    {
        var stream = client.GetStream();
        var ask = await UsbMux.ReadAsync(stream, default);
        if (ask["MessageType"] as string == "ListDevices")
        {
            var phone = new XElement("dict", new XElement("key", "DeviceID"), new XElement("integer", 4), new XElement("key", "Properties"),
                new XElement("dict", new XElement("key", "ConnectionType"), new XElement("string", "USB"), new XElement("key", "SerialNumber"), new XElement("string", "FAKE")));
            await UsbMux.WriteAsync(stream, 1, [("DeviceList", new XElement("array", Plugged ? phone : null))], default);
            return;
        }
        int code = !Plugged ? 2 : AppOpen && ask["PortNumber"] is long port && (ushort)IPAddress.NetworkToHostOrder((short)port) == Protocol.Port ? 0 : 3;
        await UsbMux.WriteAsync(stream, 1, [("MessageType", "Result"), ("Number", code)], default);
        if (code != 0) return;

        using var target = new TcpClient();
        await target.ConnectAsync(IPAddress.Loopback, _phonePort);
        _tunnels[client] = true;
        try { await Task.WhenAny(stream.CopyToAsync(target.GetStream()), target.GetStream().CopyToAsync(stream)); }
        finally { _tunnels.TryRemove(client, out _); }
    }

    public void Dispose()
    {
        _listener.Stop();
        Unplug();
    }
}
