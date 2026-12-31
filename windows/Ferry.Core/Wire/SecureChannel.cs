using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Ferry.Core.Wire;

public enum FrameKind : byte { Json = 1, Data = 2, End = 3 }

/// <summary>A decrypted frame. The payload is only valid until the next receive.</summary>
public readonly record struct Frame(FrameKind Kind, ReadOnlyMemory<byte> Payload);

/// <summary>Length-prefixed frames, used unencrypted only during the handshake.</summary>
public static class Framing
{
    public const int MaxBody = 4 * 1024 * 1024;

    public static async Task WriteAsync(Stream stream, byte[] body, CancellationToken ct)
    {
        var packet = new byte[4 + body.Length];
        BinaryPrimitives.WriteInt32BigEndian(packet, body.Length);
        body.CopyTo(packet, 4);
        await stream.WriteAsync(packet, ct);
    }

    public static async Task<byte[]> ReadAsync(Stream stream, int max, CancellationToken ct)
    {
        var head = new byte[4];
        await stream.ReadExactlyAsync(head, ct);
        int length = BinaryPrimitives.ReadInt32BigEndian(head);
        if (length < 0 || length > max) throw new InvalidDataException("Frame length out of range.");
        var body = new byte[length];
        await stream.ReadExactlyAsync(body, ct);
        return body;
    }
}

/// <summary>
/// AES-GCM frames over any stream. One sender and one receiver may work at the same time.
/// </summary>
public sealed class SecureChannel(Stream stream, byte[] sendKey, byte[] receiveKey) : IDisposable
{
    public const int ChunkSize = 256 * 1024;
    const int TagSize = 16;

    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    readonly AesGcm _sealer = new(sendKey, TagSize), _opener = new(receiveKey, TagSize);
    readonly byte[] _head = new byte[4];
    byte[] _out = new byte[8192], _in = new byte[8192];
    ulong _sent, _received;

    public async ValueTask SendAsync(FrameKind kind, ReadOnlyMemory<byte> payload, CancellationToken ct)
    {
        int plain = payload.Length + 1, body = plain + TagSize;
        if (_out.Length < body + 4) _out = new byte[body + 4];
        BinaryPrimitives.WriteInt32BigEndian(_out, body);
        _out[4] = (byte)kind;
        payload.CopyTo(_out.AsMemory(5));
        Seal(plain);
        await stream.WriteAsync(_out.AsMemory(0, body + 4), ct);
    }

    public async ValueTask<Frame> ReceiveAsync(CancellationToken ct)
    {
        await stream.ReadExactlyAsync(_head, ct);
        int body = BinaryPrimitives.ReadInt32BigEndian(_head);
        if (body <= TagSize || body > Framing.MaxBody) throw new InvalidDataException("Frame length out of range.");
        if (_in.Length < body) _in = new byte[body];
        await stream.ReadExactlyAsync(_in.AsMemory(0, body), ct);
        Open(body - TagSize);
        return new Frame((FrameKind)_in[0], _in.AsMemory(1, body - TagSize - 1));
    }

    public ValueTask SendJsonAsync(object message, CancellationToken ct) =>
        SendAsync(FrameKind.Json, JsonSerializer.SerializeToUtf8Bytes(message, message.GetType(), Json), ct);

    public ValueTask SendEndAsync(long total, CancellationToken ct)
    {
        var payload = new byte[8];
        BinaryPrimitives.WriteInt64BigEndian(payload, total);
        return SendAsync(FrameKind.End, payload, ct);
    }

    void Seal(int plain)
    {
        Span<byte> nonce = stackalloc byte[12];
        Nonce(nonce, _sent++);
        var text = _out.AsSpan(4, plain);
        _sealer.Encrypt(nonce, text, text, _out.AsSpan(4 + plain, TagSize), _out.AsSpan(0, 4));
    }

    void Open(int plain)
    {
        Span<byte> nonce = stackalloc byte[12];
        Nonce(nonce, _received++);
        var text = _in.AsSpan(0, plain);
        _opener.Decrypt(nonce, text, _in.AsSpan(plain, TagSize), text, _head);
    }

    static void Nonce(Span<byte> nonce, ulong counter)
    {
        nonce.Clear();
        BinaryPrimitives.WriteUInt64BigEndian(nonce[4..], counter);
    }

    public void Dispose()
    {
        stream.Dispose();
        _sealer.Dispose();
        _opener.Dispose();
    }
}
