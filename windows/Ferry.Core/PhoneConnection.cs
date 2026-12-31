using System.Buffers.Binary;
using System.Text.Json;
using Ferry.Core.Wire;

namespace Ferry.Core;

public static class Protocol
{
    public const int Port = 47811;
}

public sealed record PhoneInfo
{
    public string Name { get; init; } = "iPhone";
    public string Model { get; init; } = "iPhone";
    public string System { get; init; } = "";
    public double Battery { get; init; } = -1;
    public bool Charging { get; init; }
    public long FreeBytes { get; init; }
    public long TotalBytes { get; init; }
    public string PhotoAccess { get; init; } = "ask";
    public string[] Addresses { get; init; } = [];
    public string AppVersion { get; init; } = "";
}

public sealed record PhoneAsset(string Id, string Kind, double Taken, int Width, int Height, double Seconds);

public sealed record PhotoPage(int Total, PhoneAsset[] Items);

public sealed record PhoneFile(string Name, bool Folder, long Size, double Modified);

public sealed record PhoneFolder(PhoneFile[] Items);

public sealed record OutboxItem(string Id, string Name, long Size);

public sealed record OpenedFile(string Name, long Size, double Created, double Modified);

public sealed record SavedFile(string SavedTo, string Name);

public sealed record PhoneEvent(string Event, double? Battery, bool? Charging, OutboxItem[]? Items);

/// <summary>What this PC is copying right now, over its whole queue. The phone shows the same progress.</summary>
public sealed record PcActivity(bool ToPhone, double Progress, int Item, int Items, double Speed);

/// <summary>Something on the phone that can be copied to this PC.</summary>
public abstract record PhoneSource
{
    public sealed record Photo(string Id, bool Motion = false, bool Jpeg = false) : PhoneSource;
    public sealed record File(string Path) : PhoneSource;
    public sealed record Outbox(string Id) : PhoneSource;

    internal object OpenRequest => this switch
    {
        Photo p => new { op = "open", from = "photo", id = p.Id, part = p.Motion ? "motion" : "main", jpeg = p.Jpeg },
        File f => new { op = "open", from = "file", path = f.Path },
        Outbox o => new { op = "open", from = "outbox", id = o.Id },
        _ => throw new InvalidOperationException(),
    };
}

/// <summary>The phone answered, and the answer was no. The message is fit to show.</summary>
public sealed class PhoneException(string code, string message) : Exception(message)
{
    public string Code { get; } = code;
}

/// <summary>One secured connection. It handles one request at a time.</summary>
public sealed class PhoneConnection(SecureChannel channel) : IDisposable
{
    sealed record Failure(bool? Ok, string? Code, string? Error);
    sealed record WriteReply(long Offset);

    /// <summary>False once a stream was abandoned half-way, because the next reply would be garbage.</summary>
    public bool Reusable { get; private set; } = true;

    public async Task<T> CallAsync<T>(object request, CancellationToken ct)
    {
        Reusable = false;
        await channel.SendJsonAsync(request, ct);
        var reply = await ReplyAsync<T>(ct);
        Reusable = true;
        return reply;
    }

    public async Task<byte[]> ThumbnailAsync(string id, int px, CancellationToken ct)
    {
        Reusable = false;
        await channel.SendJsonAsync(new { op = "thumb", id, px }, ct);
        var frame = await channel.ReceiveAsync(ct);
        Reusable = true;
        return frame.Kind == FrameKind.Data ? frame.Payload.ToArray() : throw FailureOf(frame);
    }

    public Task<OpenedFile> OpenAsync(PhoneSource source, CancellationToken ct) => CallAsync<OpenedFile>(source.OpenRequest, ct);

    /// <summary>Streams the opened item from an offset. Returns the total size the phone reports at the end.</summary>
    public async Task<long> ReadAsync(long offset, Func<ReadOnlyMemory<byte>, ValueTask> sink, CancellationToken ct)
    {
        Reusable = false;
        await channel.SendJsonAsync(new { op = "read", offset }, ct);
        long received = offset;
        while (true)
        {
            var frame = await channel.ReceiveAsync(ct);
            if (frame.Kind == FrameKind.Data)
            {
                await sink(frame.Payload);
                received += frame.Payload.Length;
                continue;
            }
            Reusable = true;
            if (frame.Kind == FrameKind.Json) throw FailureOf(frame);
            long total = BinaryPrimitives.ReadInt64BigEndian(frame.Payload.Span);
            return total == received ? total : throw new InvalidDataException($"Expected {total} bytes but got {received}.");
        }
    }

    /// <summary>Sends a file, continuing where an earlier attempt with the same upload id stopped.</summary>
    public async Task<SavedFile> WriteAsync(
        string upload, string name, string? path, DateTimeOffset modified, bool photos, Stream source, Action<long> movedTo, CancellationToken ct)
    {
        long size = source.Length;
        var start = await CallAsync<WriteReply>(
            new { op = "write", upload, name, path = path ?? "", size, modified = modified.ToUnixTimeMilliseconds() / 1000.0, photos }, ct);
        Reusable = false;
        long at = start.Offset;
        source.Position = at;
        movedTo(at);
        var buffer = new byte[SecureChannel.ChunkSize];
        int count;
        while ((count = await source.ReadAsync(buffer, ct)) > 0)
        {
            await channel.SendAsync(FrameKind.Data, buffer.AsMemory(0, count), ct);
            movedTo(at += count);
        }
        await channel.SendEndAsync(at, ct);
        var saved = await ReplyAsync<SavedFile>(ct);
        Reusable = true;
        return saved;
    }

    public async Task<PhoneEvent> NextEventAsync(CancellationToken ct) => await ReplyAsync<PhoneEvent>(ct);

    /// <summary>After this the connection only carries events and pings.</summary>
    public async Task StartEventsAsync(CancellationToken ct)
    {
        Reusable = false;
        await channel.SendJsonAsync(new { op = "events" }, ct);
    }

    public async Task PingAsync(PcActivity? activity, CancellationToken ct) => await channel.SendJsonAsync(new { op = "ping", activity }, ct);

    async Task<T> ReplyAsync<T>(CancellationToken ct)
    {
        var frame = await channel.ReceiveAsync(ct);
        if (frame.Kind != FrameKind.Json) throw new InvalidDataException("Expected a reply, got file data.");
        var failure = JsonSerializer.Deserialize<Failure>(frame.Payload.Span, SecureChannel.Json);
        if (failure?.Ok == false) throw new PhoneException(failure.Code ?? "error", failure.Error ?? "The iPhone reported an error.");
        return JsonSerializer.Deserialize<T>(frame.Payload.Span, SecureChannel.Json) ?? throw new InvalidDataException("Empty reply.");
    }

    static Exception FailureOf(Frame frame)
    {
        if (frame.Kind != FrameKind.Json) return new InvalidDataException("Unexpected frame.");
        var failure = JsonSerializer.Deserialize<Failure>(frame.Payload.Span, SecureChannel.Json);
        return new PhoneException(failure?.Code ?? "error", failure?.Error ?? "The iPhone reported an error.");
    }

    public void Dispose() => channel.Dispose();
}
