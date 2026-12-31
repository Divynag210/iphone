using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Ferry.Core.Wire;

/// <summary>One end of the link: a stable id and a name to show people.</summary>
public sealed record Peer(string Id, string Name);

public sealed record Secured(SecureChannel Channel, Peer Peer, byte[] PairKey);

public sealed class NotPairedException() : Exception("This iPhone and PC are not paired.");

public sealed class PairingDeclinedException(string message, bool onThisPc = false) : Exception(message)
{
    public bool OnThisPc { get; } = onThisPc;
}

/// <summary>Pairing and reconnecting, as described in docs/PROTOCOL.md.</summary>
public static class Handshake
{
    const int Version = 1, MaxMessage = 16 * 1024;
    const byte PairMode = 0, ResumeMode = 1;

    /// <summary>PC side, first contact. Shows a code and waits for Allow on the phone.</summary>
    public static async Task<Secured> PairAsync(
        Stream stream, Peer me, Action<string, Peer> showCode, Func<CancellationToken, Task<bool>> confirm, CancellationToken ct)
    {
        using var mine = new Ephemeral();
        await SendAsync(stream, new() { Type = "hello", V = Version, Mode = "pair", Id = me.Id, Name = me.Name, Commit = mine.Commitment }, ct);
        var phone = await ReceiveAsync(stream, "hello", ct);
        await SendAsync(stream, new() { Type = "reveal", Pub = mine.Public, Nonce = mine.Nonce }, ct);

        var peer = new Peer(Need(phone.Id), phone.Name ?? "iPhone");
        var transcript = Transcript(PairMode, me.Id, peer.Id, mine.Public, mine.Nonce, Need(phone.Pub), Need(phone.Nonce));
        var secret = mine.Agree(phone.Pub!);
        var pairKey = PairKey(secret, transcript);
        var keys = new SessionKeys(secret, pairKey, transcript);
        showCode(Code(transcript), peer);

        var verdict = await ReceiveAsync(stream, null, ct);
        if (verdict.Type != "allow") throw new PairingDeclinedException("Pairing was declined on the iPhone.");
        if (!Same(verdict.Mac, keys.PhoneMac)) throw new CryptographicException("The iPhone could not prove who it is.");
        if (!await confirm(ct)) throw new PairingDeclinedException("Pairing was cancelled on this PC.", onThisPc: true);
        await SendAsync(stream, new() { Type = "auth", Mac = keys.PcMac }, ct);
        return new Secured(new SecureChannel(stream, keys.PcToPhone, keys.PhoneToPc), peer, pairKey);
    }

    /// <summary>PC side, every later connection.</summary>
    public static async Task<Secured> ResumeAsync(Stream stream, Peer me, Func<string, byte[]?> keyFor, CancellationToken ct)
    {
        using var mine = new Ephemeral();
        await SendAsync(stream, new() { Type = "hello", V = Version, Mode = "resume", Id = me.Id, Name = me.Name, Pub = mine.Public, Nonce = mine.Nonce }, ct);
        var phone = await ReceiveAsync(stream, null, ct);
        if (phone.Type == "unpaired") throw new NotPairedException();
        if (phone.Type != "hello") throw new InvalidDataException("Unexpected handshake reply.");

        var peer = new Peer(Need(phone.Id), phone.Name ?? "iPhone");
        var pairKey = keyFor(peer.Id) ?? throw new NotPairedException();
        var transcript = Transcript(ResumeMode, me.Id, peer.Id, mine.Public, mine.Nonce, Need(phone.Pub), Need(phone.Nonce));
        var keys = new SessionKeys(mine.Agree(phone.Pub!), pairKey, transcript);
        if (!Same(phone.Mac, keys.PhoneMac)) throw new NotPairedException();
        await SendAsync(stream, new() { Type = "auth", Mac = keys.PcMac }, ct);
        return new Secured(new SecureChannel(stream, keys.PcToPhone, keys.PhoneToPc), peer, pairKey);
    }

    /// <summary>Phone side. The real phone runs the Swift twin of this; tests and the demo phone run this one.</summary>
    public static async Task<Secured> AcceptAsync(
        Stream stream, Peer me, Func<string, byte[]?> keyFor, Func<string, Peer, Task<bool>> allow, CancellationToken ct)
    {
        using var mine = new Ephemeral();
        var pc = await ReceiveAsync(stream, "hello", ct);
        var peer = new Peer(Need(pc.Id), pc.Name ?? "PC");
        byte[] pairKey, transcript;
        SessionKeys keys;

        if (pc.Mode == "pair")
        {
            await SendAsync(stream, new() { Type = "hello", Id = me.Id, Name = me.Name, Pub = mine.Public, Nonce = mine.Nonce }, ct);
            var reveal = await ReceiveAsync(stream, "reveal", ct);
            if (!Same(pc.Commit, Commitment(Need(reveal.Pub), Need(reveal.Nonce)))) throw new CryptographicException("The commitment does not match.");
            transcript = Transcript(PairMode, peer.Id, me.Id, reveal.Pub!, reveal.Nonce!, mine.Public, mine.Nonce);
            var secret = mine.Agree(reveal.Pub!);
            pairKey = PairKey(secret, transcript);
            keys = new SessionKeys(secret, pairKey, transcript);
            if (!await allow(Code(transcript), peer))
            {
                await SendAsync(stream, new() { Type = "deny" }, ct);
                throw new PairingDeclinedException("Pairing was declined.");
            }
            await SendAsync(stream, new() { Type = "allow", Mac = keys.PhoneMac }, ct);
        }
        else
        {
            var known = keyFor(peer.Id);
            if (known is null)
            {
                await SendAsync(stream, new() { Type = "unpaired", Id = me.Id }, ct);
                throw new NotPairedException();
            }
            pairKey = known;
            transcript = Transcript(ResumeMode, peer.Id, me.Id, Need(pc.Pub), Need(pc.Nonce), mine.Public, mine.Nonce);
            keys = new SessionKeys(mine.Agree(pc.Pub!), pairKey, transcript);
            await SendAsync(stream, new() { Type = "hello", Id = me.Id, Name = me.Name, Pub = mine.Public, Nonce = mine.Nonce, Mac = keys.PhoneMac }, ct);
        }

        var auth = await ReceiveAsync(stream, "auth", ct);
        if (!Same(auth.Mac, keys.PcMac)) throw new CryptographicException("The PC could not prove who it is.");
        return new Secured(new SecureChannel(stream, keys.PhoneToPc, keys.PcToPhone), peer, pairKey);
    }

    static byte[] Transcript(byte mode, string pcId, string phoneId, byte[] pcPub, byte[] pcNonce, byte[] phonePub, byte[] phoneNonce)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        hash.AppendData("ferry/1"u8);
        hash.AppendData([mode]);
        Span<byte> length = stackalloc byte[2];
        foreach (var part in new[] { Encoding.UTF8.GetBytes(pcId), Encoding.UTF8.GetBytes(phoneId), pcPub, pcNonce, phonePub, phoneNonce })
        {
            BinaryPrimitives.WriteUInt16BigEndian(length, (ushort)part.Length);
            hash.AppendData(length);
            hash.AppendData(part);
        }
        return hash.GetHashAndReset();
    }

    static string Code(byte[] transcript)
    {
        var hash = SHA256.HashData([.. "ferry/1 code"u8, .. transcript]);
        return (BinaryPrimitives.ReadUInt32BigEndian(hash) % 1_000_000).ToString("D6");
    }

    static byte[] PairKey(byte[] secret, byte[] transcript) =>
        HKDF.DeriveKey(HashAlgorithmName.SHA256, secret, 32, transcript, "ferry/1 pair"u8.ToArray());

    static byte[] Commitment(byte[] pub, byte[] nonce) => SHA256.HashData([.. "ferry/1 commit"u8, .. pub, .. nonce]);

    static bool Same(byte[]? given, byte[] expected) => given is not null && CryptographicOperations.FixedTimeEquals(given, expected);

    static T Need<T>(T? value) where T : class => value ?? throw new InvalidDataException("A handshake field is missing.");

    static Task SendAsync(Stream stream, Message message, CancellationToken ct) =>
        Framing.WriteAsync(stream, JsonSerializer.SerializeToUtf8Bytes(message, SecureChannel.Json), ct);

    static async Task<Message> ReceiveAsync(Stream stream, string? expected, CancellationToken ct)
    {
        var body = await Framing.ReadAsync(stream, MaxMessage, ct);
        var message = JsonSerializer.Deserialize<Message>(body, SecureChannel.Json) ?? throw new InvalidDataException("Empty handshake message.");
        if (expected is not null && message.Type != expected) throw new InvalidDataException($"Expected {expected}, got {message.Type}.");
        return message;
    }

    sealed record Message
    {
        public string Type { get; init; } = "";
        public int? V { get; init; }
        public string? Mode { get; init; }
        public string? Id { get; init; }
        public string? Name { get; init; }
        public byte[]? Commit { get; init; }
        public byte[]? Pub { get; init; }
        public byte[]? Nonce { get; init; }
        public byte[]? Mac { get; init; }
    }

    sealed class Ephemeral : IDisposable
    {
        readonly ECDiffieHellman _key = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);
        public byte[] Public { get; }
        public byte[] Nonce { get; } = RandomNumberGenerator.GetBytes(32);
        public byte[] Commitment => Handshake.Commitment(Public, Nonce);

        public Ephemeral()
        {
            var q = _key.ExportParameters(false).Q;
            Public = [4, .. q.X!, .. q.Y!];
        }

        public byte[] Agree(byte[] otherPublic)
        {
            if (otherPublic.Length != 65 || otherPublic[0] != 4) throw new CryptographicException("Malformed public key.");
            using var other = ECDiffieHellman.Create(new ECParameters
            {
                Curve = ECCurve.NamedCurves.nistP256,
                Q = new ECPoint { X = otherPublic[1..33], Y = otherPublic[33..] },
            });
            return _key.DeriveRawSecretAgreement(other.PublicKey);
        }

        public void Dispose() => _key.Dispose();
    }

    sealed class SessionKeys
    {
        public byte[] PcToPhone { get; }
        public byte[] PhoneToPc { get; }
        public byte[] PhoneMac { get; }
        public byte[] PcMac { get; }

        public SessionKeys(byte[] secret, byte[] pairKey, byte[] transcript)
        {
            var bytes = HKDF.DeriveKey(HashAlgorithmName.SHA256, secret, 96, pairKey, [.. "ferry/1 session"u8, .. transcript]);
            PcToPhone = bytes[..32];
            PhoneToPc = bytes[32..64];
            PhoneMac = HMACSHA256.HashData(bytes.AsSpan(64), "phone"u8);
            PcMac = HMACSHA256.HashData(bytes.AsSpan(64), "pc"u8);
        }
    }
}
