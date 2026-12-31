using System.Text.Json;
using Ferry.Core.Wire;

namespace Ferry.Core;

public sealed record PairedPhone(string Id, string Name, byte[] Key, string[] Addresses);

/// <summary>
/// Remembers this PC's identity and the phones it is paired with. Keys pass through
/// <paramref name="protect"/> before they reach the disk (the app uses Windows DPAPI).
/// </summary>
public sealed class PairingStore
{
    sealed record Saved(string Id, PairedPhone[] Phones);

    readonly string? _path;
    readonly Func<byte[], byte[]> _protect;
    readonly Lock _gate = new();
    PairedPhone[] _phones = [];

    public Peer Me { get; }

    public PairingStore(string? path, Func<byte[], byte[]> protect, Func<byte[], byte[]> unprotect)
    {
        _path = path;
        _protect = protect;
        string? id = null;
        try
        {
            if (path is not null && File.Exists(path) && JsonSerializer.Deserialize<Saved>(File.ReadAllBytes(path)) is { } saved)
            {
                id = saved.Id;
                _phones = [.. saved.Phones.Select(p => p with { Key = unprotect(p.Key) })];
            }
        }
        catch (Exception e) when (e is IOException or JsonException or System.Security.Cryptography.CryptographicException)
        {
            _phones = []; // Unreadable pairings only mean the phone has to be allowed again.
        }
        Me = new Peer(id ?? Guid.NewGuid().ToString("N"), Environment.MachineName);
        if (id is null) Write();
    }

    /// <summary>Nothing is written to disk.</summary>
    public static PairingStore InMemory() => new(null, k => k, k => k);

    public IReadOnlyList<PairedPhone> Phones => _phones;

    public byte[]? KeyFor(string phoneId) => _phones.FirstOrDefault(p => p.Id == phoneId)?.Key;

    public void Save(PairedPhone phone)
    {
        lock (_gate)
        {
            _phones = [phone, .. _phones.Where(p => p.Id != phone.Id)];
            Write();
        }
    }

    public void Forget(string phoneId)
    {
        lock (_gate)
        {
            _phones = [.. _phones.Where(p => p.Id != phoneId)];
            Write();
        }
    }

    void Write()
    {
        if (_path is null) return;
        Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
        var saved = new Saved(Me.Id, [.. _phones.Select(p => p with { Key = _protect(p.Key) })]);
        File.WriteAllBytes(_path + ".new", JsonSerializer.SerializeToUtf8Bytes(saved));
        File.Move(_path + ".new", _path, overwrite: true);
    }
}
