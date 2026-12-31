using System.Diagnostics;
using System.Net;
using System.Security.Cryptography;
using Ferry.Core;
using Ferry.Core.Transport;

namespace Ferry.Probe;

/// <summary>
/// Runs real transfers against a real phone app, through the same engine the Windows app uses.
/// GitHub Actions points it at the iPhone simulator; it also works over a cable.
/// </summary>
static class PhoneCheck
{
    public sealed record Options(bool Cable, string? Host, string? State, string? ExpectPhoto, string? SavePhoto, bool ExpectOutbox, bool Quick, bool Show, int Hold);

    static int _failures;

    static void Check(string what, bool ok, string detail = "")
    {
        if (!ok) _failures++;
        Console.WriteLine($"{(ok ? "PASS" : "FAIL")}  {what}{(detail.Length > 0 ? $"  ({detail})" : "")}");
    }

    public static async Task<int> RunAsync(Options options)
    {
        var folder = Directory.CreateTempSubdirectory("ferry-check").FullName;
        var store = options.State is null ? PairingStore.InMemory() : new PairingStore(options.State, k => k, k => k);
        bool alreadyPaired = store.Phones.Count > 0;
        bool sawCode = false, isUp = false;
        int drops = 0;
        var events = new System.Collections.Concurrent.ConcurrentQueue<PhoneEvent>();
        var usb = Environment.GetEnvironmentVariable("FERRY_USBMUX") is { } address ? new UsbMux(IPEndPoint.Parse(address)) : null; // A pretend cable.
        await using var link = new PhoneLink(store, usb) { UseCable = options.Cable };
        link.StatusChanged += s =>
        {
            if (isUp && s.State != LinkState.Connected) drops++;
            isUp = s.State == LinkState.Connected;
            Console.WriteLine($"      {DateTime.Now:HH:mm:ss} link: {s.State} {(s.Kind == LinkKind.None ? "" : s.Kind)} {(s.Code is null ? "" : $"code {s.Code}")}");
            if (s.Code is not null) sawCode = true;
            if (s.ConfirmHere) link.AnswerPairing(true);
        };
        link.EventReceived += events.Enqueue;
        await using var queue = new TransferQueue(link, folder);
        link.Start();

        var clock = Stopwatch.StartNew();
        while (link.Status.State != LinkState.Connected && clock.Elapsed < TimeSpan.FromSeconds(120))
        {
            if (options.Host is not null && link.Status.State == LinkState.Searching)
                link.Connect(new IPEndPoint(IPAddress.Parse(options.Host), Protocol.Port));
            await Task.Delay(1000);
        }
        Check("connects", link.Status.State == LinkState.Connected, $"{link.Status.State} after {clock.Elapsed.TotalSeconds:0}s");
        if (link.Status is not { State: LinkState.Connected, Phone: { } phone }) return 1;
        Check(alreadyPaired ? "remembers the pairing" : "pairs with a code", sawCode != alreadyPaired);
        Console.WriteLine($"      {phone.Model}, {phone.System}, app {phone.AppVersion}, photos {phone.PhotoAccess}, {phone.FreeBytes >> 30} GB free, {phone.Addresses.Length} address(es)");

        async Task Step(string what, Func<Task> step)
        {
            try { await step().WaitAsync(TimeSpan.FromMinutes(3)); }
            catch (Exception e) { Check(what, false, $"{e.GetType().Name}: {e.Message}"); }
        }

        await Step("photo library", async () =>
        {
            var page = await link.UseAsync((p, ct) => p.CallAsync<PhotoPage>(new { op = "photos", offset = 0, limit = 40 }, ct), default);
            Check("lists photos", page.Total > 0 && page.Items.Length > 0, $"{page.Total} in the library");
            if (page.Items.Length == 0) return;

            var thumb = await link.UseAsync((p, ct) => p.ThumbnailAsync(page.Items[0].Id, 240, ct), default);
            Check("makes thumbnails", thumb is [0xFF, 0xD8, ..], $"{thumb.Length} bytes");

            int take = options.Quick ? 1 : Math.Min(6, page.Items.Length);
            var jobs = page.Items.Take(take).Select(a => queue.Receive(new PhoneSource.Photo(a.Id), a.Id)).ToList();
            await Finish(jobs);
            Check("copies originals", jobs.All(j => j.State is TransferState.Done or TransferState.Skipped), Describe(jobs));
            if (options.ExpectPhoto is not null)
            {
                var expected = Hash(options.ExpectPhoto);
                Check("originals are byte for byte the same", jobs.Any(j => File.Exists(j.LocalPath) && Hash(j.LocalPath!) == expected));
            }

            if (page.Items.FirstOrDefault(a => a.Kind != "video") is { } still)
            {
                var jpeg = queue.Receive(new PhoneSource.Photo(still.Id, Jpeg: true), still.Id, folder: "jpeg");
                await Finish([jpeg]);
                Check("converts to JPEG", jpeg.State == TransferState.Done && File.ReadAllBytes(jpeg.LocalPath!) is [0xFF, 0xD8, ..], Describe([jpeg]));
            }

            // The same data must come out when a read starts in the middle.
            var source = new PhoneSource.Photo(page.Items[0].Id);
            var whole = await ReadAsync(link, source, 0);
            var tail = await ReadAsync(link, source, whole.Length / 2);
            Check("resumes a download half-way", tail.AsSpan().SequenceEqual(whole.AsSpan(whole.Length / 2)), $"{tail.Length} of {whole.Length} bytes");
        });

        if (!options.Quick)
        {
            await Step("files", async () =>
            {
                var path = Path.Combine(folder, "Ferry check ü 1.bin");
                var data = RandomNumberGenerator.GetBytes(9_000_000);
                File.WriteAllBytes(path, data);
                var sent = queue.Send(path, "Ferry check");
                await Finish([sent]);
                Check("sends a file to the iPhone", sent.State == TransferState.Done, Describe([sent]));

                var list = await link.UseAsync((p, ct) => p.CallAsync<PhoneFolder>(new { op = "files", path = "Ferry check" }, ct), default);
                Check("lists files", list.Items.Any(f => f.Name == Path.GetFileName(path) && f.Size == data.Length), $"{list.Items.Length} item(s)");
                var back = await ReadAsync(link, new PhoneSource.File("Ferry check/" + Path.GetFileName(path)), 0);
                Check("reads the file back unchanged", back.AsSpan().SequenceEqual(data));

                try
                {
                    await link.UseAsync((p, ct) => p.OpenAsync(new PhoneSource.File("../Library/Preferences"), ct), default);
                    Check("refuses paths outside its folder", false);
                }
                catch (PhoneException e) { Check("refuses paths outside its folder", true, e.Message); }
            });

            await Step("interrupted upload", async () =>
            {
                var data = RandomNumberGenerator.GetBytes(6_000_000);
                var upload = Guid.NewGuid().ToString("N");
                try
                {
                    await link.UseAsync(async (p, ct) =>
                    {
                        await p.WriteAsync(upload, "resumed.bin", "Ferry check", DateTimeOffset.UtcNow, false, new FailingStream(data, 3_000_000), _ => { }, ct);
                        return true;
                    }, default);
                }
                catch (LinkLostException) { }
                await Task.Delay(500);
                long first = -1;
                var saved = await link.UseAsync((p, ct) => p.WriteAsync(upload, "resumed.bin", "Ferry check", DateTimeOffset.UtcNow, false, new MemoryStream(data),
                    at => { if (first < 0) first = at; }, ct), default);
                var back = await ReadAsync(link, new PhoneSource.File("Ferry check/" + saved.Name), 0);
                Check("resumes an upload half-way", first > 0 && back.AsSpan().SequenceEqual(data), $"continued at {first}");
            });
        }

        if (options.SavePhoto is not null)
            await Step("save to Photos", async () =>
            {
                Task<PhotoPage> Page() => link.UseAsync((p, ct) => p.CallAsync<PhotoPage>(new { op = "photos", offset = 0, limit = 1 }, ct), default);
                int before = (await Page()).Total;
                var job = queue.Send(options.SavePhoto, toPhotos: true);
                await Finish([job]);
                int after = (await Page()).Total;
                Check("saves a picture into Photos", job.State == TransferState.Done && job.Note == "Saved to Photos" && after == before + 1, $"{Describe([job])}, {before} then {after}");
            });

        if (options.ExpectOutbox)
            await Step("outbox", async () =>
            {
                PhoneEvent? waiting = null;
                for (int i = 0; i < 40 && waiting is null; i++)
                {
                    waiting = events.FirstOrDefault(e => e.Event == "outbox" && e.Items is { Length: > 0 });
                    await Task.Delay(250);
                }
                Check("hears what the iPhone wants to send", waiting is not null);
                if (waiting?.Items is not [var item, ..]) return;
                var job = queue.Receive(new PhoneSource.Outbox(item.Id), item.Name, item.Size);
                await Finish([job]);
                Check("receives what the iPhone sent", job.State == TransferState.Done && new FileInfo(job.LocalPath!).Length == item.Size, Describe([job]));
            });

        if (options.Show)
            await Step("slow upload", async () =>
            {
                // Slow enough to watch the ferry cross on the iPhone, and to take a picture of it.
                Console.WriteLine("      slow upload");
                await link.UseAsync((p, ct) => p.WriteAsync(Guid.NewGuid().ToString("N"), "Holiday video.mov", "", DateTimeOffset.UtcNow, false,
                    new SlowStream(new byte[24_000_000]), at => link.Activity = new PcActivity(true, (2 + at / 24e6) / 5, 3, 5, 31e6), ct), default);
                link.Activity = null;
            });

        if (!options.Quick) await Step("speed", async () =>
        {
            // Never finished on purpose, so nothing stays on the phone.
            var clock = new Stopwatch();
            long moved = 0;
            try
            {
                await link.UseAsync(async (p, ct) =>
                {
                    clock.Start();
                    await p.WriteAsync(Guid.NewGuid().ToString("N"), "speed.bin", "", DateTimeOffset.UtcNow, false, new FailingStream(new byte[120_000_000], 110_000_000), at => moved = at, ct);
                    return true;
                }, default);
            }
            catch (LinkLostException) { }
            Console.WriteLine($"      to the iPhone: {moved / 1e6 / clock.Elapsed.TotalSeconds:0} MB/s");
        });

        if (options.Hold > 0) await Task.Delay(TimeSpan.FromSeconds(options.Hold));
        Check("stays connected the whole time", drops == 0, $"{drops} interruption(s)");

        try { Directory.Delete(folder, true); } catch (IOException) { }
        Console.WriteLine(_failures == 0 ? "All checks passed." : $"{_failures} check(s) failed.");
        return _failures == 0 ? 0 : 1;
    }

    static async Task Finish(IReadOnlyCollection<TransferJob> jobs)
    {
        for (int i = 0; i < 1200 && jobs.Any(j => !j.IsFinished); i++) await Task.Delay(100);
    }

    static string Describe(IEnumerable<TransferJob> jobs) => string.Join(", ", jobs.Select(j => $"{j.Name} {j.Size} {j.State}{(j.Note is null ? "" : $": {j.Note}")}"));

    static string Hash(string path) => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path)));

    static Task<byte[]> ReadAsync(PhoneLink link, PhoneSource source, long offset) => link.UseAsync(async (p, ct) =>
    {
        await p.OpenAsync(source, ct);
        var data = new MemoryStream();
        await p.ReadAsync(offset, chunk => { data.Write(chunk.Span); return ValueTask.CompletedTask; }, ct);
        return data.ToArray();
    }, default);

    sealed class SlowStream(byte[] data) : MemoryStream(data)
    {
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
        {
            await Task.Delay(90, ct);
            return await base.ReadAsync(buffer, ct);
        }
    }

    /// <summary>Breaks off after a number of bytes, like a pulled cable.</summary>
    sealed class FailingStream(byte[] data, int failAt) : MemoryStream(data)
    {
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default) =>
            Position >= failAt ? throw new IOException("Pulled.") : base.ReadAsync(buffer, ct);
    }
}
