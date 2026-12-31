using System.Net;
using System.Text;
using Ferry.Core;
using Ferry.Core.Transport;
using Ferry.Core.Wire;
using Ferry.Probe;

namespace Ferry.Tests;

/// <summary>The whole engine against a stand-in phone, over a fake cable and a loopback "Wi-Fi".</summary>
public abstract class EngineTest : IAsyncDisposable
{
    protected readonly string _folder = Directory.CreateTempSubdirectory("ferry-tests").FullName;
    protected readonly FakePhone _phone = new(photos: 30, photoBytes: 1_000_000);
    protected readonly FakeUsbMux _usb;
    protected readonly PairingStore _store = PairingStore.InMemory();
    protected readonly PhoneLink _link;
    protected readonly TransferQueue _queue;
    protected readonly List<LinkStatus> _seen = [];

    protected EngineTest()
    {
        _usb = new FakeUsbMux(_phone.Port);
        _link = new PhoneLink(_store, new UsbMux(_usb.Endpoint));
        _link.StatusChanged += s => { lock (_seen) _seen.Add(s); };
        _queue = new TransferQueue(_link, _folder);
    }

    protected static async Task Until(Func<bool> condition, int seconds = 15)
    {
        for (int i = 0; i < seconds * 50 && !condition(); i++) await Task.Delay(20);
        Assert.True(condition(), "Timed out waiting.");
    }

    protected Task Connected(LinkKind kind) => Until(() => _link.Status is { State: LinkState.Connected } s && s.Kind == kind);

    public async ValueTask DisposeAsync()
    {
        await _queue.DisposeAsync();
        await _link.DisposeAsync();
        await _phone.DisposeAsync();
        _usb.Dispose();
        try { Directory.Delete(_folder, true); } catch (IOException) { }
        GC.SuppressFinalize(this);
    }
}

public sealed class PairingTests : EngineTest
{
    [Fact]
    public async Task Cable_pairs_with_matching_codes_and_remembers()
    {
        string? phoneCode = null;
        _phone.Allow = (code, _) => { phoneCode = code; return Task.FromResult(true); };
        _link.Start();
        await Connected(LinkKind.Cable);

        Assert.Equal(6, phoneCode!.Length);
        Assert.Contains(_seen, s => s.State == LinkState.Pairing && s.Code == phoneCode && !s.ConfirmHere);
        Assert.Equal("iPhone 12", _link.Status.Phone!.Model);

        phoneCode = null;
        _phone.DropConnections();
        await Until(() => { lock (_seen) return _seen.Count(s => s.State == LinkState.Connected) == 2; });
        Assert.Null(phoneCode); // No second prompt.
    }

    [Fact]
    public async Task Declining_on_the_phone_sticks_until_asked_again()
    {
        int asked = 0;
        _phone.Allow = (_, _) => Task.FromResult(++asked > 1);
        _link.Start();
        await Until(() => _link.Status.State == LinkState.Declined);
        await Task.Delay(1500);
        Assert.Equal(1, asked);
        _link.TryAgain();
        await Connected(LinkKind.Cable);
    }

    [Fact]
    public async Task Wifi_pairing_also_needs_a_yes_on_the_pc()
    {
        _usb.Plugged = false;
        _link.Start();
        _link.Connect(new IPEndPoint(IPAddress.Loopback, _phone.Port));
        await Until(() => _link.Status is { State: LinkState.Pairing, ConfirmHere: true });
        await Task.Delay(300);
        Assert.Equal(LinkState.Pairing, _link.Status.State);
        Assert.Empty(_store.Phones);
        _link.AnswerPairing(true);
        await Connected(LinkKind.Wifi);
    }

    [Fact]
    public async Task Wifi_refusal_is_shown_and_can_be_asked_again()
    {
        int asked = 0;
        _usb.Plugged = false;
        _phone.Allow = (_, _) => Task.FromResult(++asked > 1);
        _link.StatusChanged += s => { if (s.ConfirmHere) _link.AnswerPairing(true); };
        _link.Start();
        _link.Connect(new IPEndPoint(IPAddress.Loopback, _phone.Port));
        await Until(() => _link.Status.State == LinkState.Declined);
        await Task.Delay(1500);
        Assert.Equal(1, asked);
        _link.TryAgain();
        await Connected(LinkKind.Wifi);
    }

    [Fact]
    public async Task Says_so_when_the_app_is_closed()
    {
        _usb.AppOpen = false;
        _link.Start();
        await Until(() => _link.Status.State == LinkState.AppClosed);
        _usb.AppOpen = true;
        await Connected(LinkKind.Cable);
    }

}

public sealed class CopyTests : EngineTest
{
    [Fact]
    public async Task Copies_photos_with_dates_and_skips_what_is_already_there()
    {
        _link.Start();
        var jobs = _phone.Photos.Select(a => _queue.Receive(new PhoneSource.Photo(a.Id), a.Id)).ToList();
        await Until(() => jobs.All(j => j.IsFinished));
        Assert.All(jobs, j => Assert.Equal(TransferState.Done, j.State));

        var expected = _phone.Photo("asset-3");
        var path = Path.Combine(_folder, expected.Name);
        Assert.Equal(expected.Data, File.ReadAllBytes(path));
        Assert.Equal(expected.Created, new DateTimeOffset(File.GetLastWriteTimeUtc(path)).ToUnixTimeSeconds());
        Assert.Empty(Directory.GetFiles(_folder, "*.ferrypart"));

        var again = _queue.Receive(new PhoneSource.Photo("asset-3"), "again");
        await Until(() => again.IsFinished);
        Assert.Equal(TransferState.Skipped, again.State);

        // Same name, different content: both are kept.
        File.WriteAllText(path, "something else");
        var other = _queue.Receive(new PhoneSource.Photo("asset-3"), "other");
        await Until(() => other.IsFinished);
        Assert.Equal(TransferState.Done, other.State);
        Assert.EndsWith("(2).HEIC", other.LocalPath);
        Assert.Equal("something else", File.ReadAllText(path));
    }

}

public sealed class UnplugTests : EngineTest
{
    [Fact]
    public async Task Pulling_the_cable_continues_over_wifi_from_the_same_byte()
    {
        var video = new byte[12_000_000];
        new Random(1).NextBytes(video);
        _phone.Files["clip.mov"] = new FakePhone.Item("clip.mov", video, 1_700_000_000);
        _phone.Pace = () => Task.Delay(25);
        _link.Start();
        await Connected(LinkKind.Cable);
        // The phone reports its Wi-Fi address; here that is loopback, on the test phone's own port.
        var download = _queue.Receive(new PhoneSource.File("clip.mov"), "clip.mov");
        await Until(() => download.Moved > 3_000_000);

        _usb.Unplug();
        _link.Connect(new IPEndPoint(IPAddress.Loopback, _phone.Port));
        await Until(() => download.IsFinished, 30);

        Assert.Equal(TransferState.Done, download.State);
        Assert.Equal(LinkKind.Wifi, _link.Status.Kind);
        Assert.Equal(video, File.ReadAllBytes(download.LocalPath!));
        Assert.Equal(2, _phone.ReadOffsets.Count);
        Assert.True(_phone.ReadOffsets.Last() >= 3_000_000);
    }

}

public sealed class PlugInTests : EngineTest
{
    [Fact]
    public async Task Plugging_in_moves_a_running_upload_to_the_cable()
    {
        _usb.Plugged = false;
        var data = new byte[12_000_000];
        new Random(2).NextBytes(data);
        var path = Path.Combine(_folder, "big.bin");
        File.WriteAllBytes(path, data);
        _link.StatusChanged += s => { if (s.ConfirmHere) _link.AnswerPairing(true); };
        _phone.Pace = () => Task.Delay(100);
        _link.Start();
        _link.Connect(new IPEndPoint(IPAddress.Loopback, _phone.Port));
        await Connected(LinkKind.Wifi);
        var upload = _queue.Send(path, "Docs");
        await Until(() => upload.Moved > 1_000_000);

        _usb.Plugged = true;
        await Connected(LinkKind.Cable);
        await Until(() => upload.IsFinished, 30);
        Assert.Equal(TransferState.Done, upload.State);
        Assert.Equal(data, _phone.Files["Docs/big.bin"].Data);
    }

}

public sealed class QueueTests : EngineTest
{
    [Fact]
    public async Task Receives_what_the_phone_sends_and_tells_it_so()
    {
        _phone.Outbox["one"] = new FakePhone.Item("note.txt", Encoding.UTF8.GetBytes("hello"), 1_700_000_000);
        var got = new List<TransferJob>();
        _link.EventReceived += e =>
        {
            if (e.Event != "outbox") return;
            foreach (var item in e.Items ?? []) got.Add(_queue.Receive(new PhoneSource.Outbox(item.Id), item.Name, item.Size));
        };
        _link.Start();
        await Until(() => got.Count == 1 && got[0].IsFinished);
        Assert.Equal("hello", File.ReadAllText(Path.Combine(_folder, "note.txt")));
        Assert.Empty(_phone.Outbox);
    }

    [Fact]
    public async Task Cancel_stops_and_retry_starts_over()
    {
        _phone.Files["slow.bin"] = new FakePhone.Item("slow.bin", new byte[8_000_000], 1_700_000_000);
        _phone.Pace = () => Task.Delay(40);
        _link.Start();
        var job = _queue.Receive(new PhoneSource.File("slow.bin"), "slow.bin");
        await Until(() => job.Moved > 500_000);
        _queue.Cancel(job);
        await Until(() => job.State == TransferState.Cancelled);
        Assert.Empty(Directory.GetFiles(_folder));

        _phone.Pace = () => Task.CompletedTask;
        _queue.Retry(job);
        await Until(() => job.State == TransferState.Done);
        Assert.Equal(8_000_000, new FileInfo(job.LocalPath!).Length);
    }

    [Fact]
    public async Task Reports_what_the_phone_says_when_a_file_is_gone()
    {
        _link.Start();
        var job = _queue.Receive(new PhoneSource.File("missing.txt"), "missing.txt");
        await Until(() => job.IsFinished);
        Assert.Equal(TransferState.Failed, job.State);
        Assert.Equal("That item is no longer on the iPhone.", job.Note);
    }

}

public sealed class SmallTests
{
    [Theory]
    [InlineData("IMG_0001.HEIC", "IMG_0001.HEIC")]
    [InlineData("../../evil.exe", ".._.._evil.exe")]
    [InlineData("a:b?c*.txt", "a_b_c_.txt")]
    [InlineData("name. ", "name")]
    [InlineData("con.txt", "_con.txt")]
    [InlineData("...", "file")]
    [InlineData("Mu\u0308ller.pdf", "M\u00FCller.pdf")] // The iPhone writes "u" and dots, Windows expects one letter.
    public void Names_are_made_safe(string given, string expected) => Assert.Equal(expected, TransferQueue.SafeName(given));

    [Fact]
    public async Task A_wrong_pair_key_is_refused_by_both_sides()
    {
        var (pc, phone) = await ConnectedPair();
        var accept = Handshake.AcceptAsync(phone, new Peer("phone", "iPhone"), _ => new byte[32], (_, _) => Task.FromResult(true), default);
        await Assert.ThrowsAsync<NotPairedException>(() => Handshake.ResumeAsync(pc, new Peer("pc", "PC"), _ => [.. Enumerable.Repeat((byte)1, 32)], default));
        pc.Dispose();
        await Assert.ThrowsAnyAsync<Exception>(() => accept);
    }

    [Fact]
    public async Task A_changed_byte_is_noticed()
    {
        var (a, b) = await ConnectedPair();
        byte[] one = new byte[32], two = [.. Enumerable.Repeat((byte)9, 32)];
        using var sender = new SecureChannel(a, one, two);
        var packet = new MemoryStream();
        using (var copy = new SecureChannel(packet, one, two)) await copy.SendAsync(FrameKind.Data, "hello"u8.ToArray(), default);
        var bytes = packet.ToArray();
        bytes[^1] ^= 1;
        await a.WriteAsync(bytes);
        using var receiver = new SecureChannel(b, two, one);
        await Assert.ThrowsAnyAsync<System.Security.Cryptography.CryptographicException>(async () => await receiver.ReceiveAsync(default));
    }

    [Fact]
    public void Reads_a_bonjour_answer_with_compressed_names()
    {
        var p = new List<byte> { 0, 0, 0x84, 0, 0, 0, 0, 1, 0, 0, 0, 2 };
        void Label(string s) { p.Add((byte)s.Length); p.AddRange(Encoding.ASCII.GetBytes(s)); }
        int service = p.Count;
        Label("_ferrylink"); Label("_tcp"); Label("local"); p.Add(0);
        p.AddRange([0, 12, 0, 1, 0, 0, 0, 10, 0, 9]);
        int instance = p.Count;
        Label("Ferry1"); p.AddRange([0xC0, (byte)service]);
        p.AddRange([0xC0, (byte)instance, 0, 33, 0, 1, 0, 0, 0, 10, 0, 8, 0, 0, 0, 0, 0xBA, 0xC3, 0xC0, (byte)service]);
        var text = new List<byte>();
        foreach (var s in new[] { "id=abc", "name=My iPhone" }) { text.Add((byte)s.Length); text.AddRange(Encoding.UTF8.GetBytes(s)); }
        p.AddRange([0xC0, (byte)instance, 0, 16, 0, 1, 0, 0, 0, 10, 0, (byte)text.Count]);
        p.AddRange(text);

        Assert.Equal(new Bonjour.Answer("abc", "My iPhone", 47811), Bonjour.Parse([.. p]));
        Assert.Null(Bonjour.Parse([.. p.Take(p.Count - 3)]));
        Assert.Null(Bonjour.Parse([1, 2, 3]));
    }

    static async Task<(System.Net.Sockets.NetworkStream, System.Net.Sockets.NetworkStream)> ConnectedPair()
    {
        var listener = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var client = new System.Net.Sockets.TcpClient();
        await client.ConnectAsync((IPEndPoint)listener.LocalEndpoint);
        var server = await listener.AcceptTcpClientAsync();
        listener.Stop();
        return (client.GetStream(), server.GetStream());
    }
}
