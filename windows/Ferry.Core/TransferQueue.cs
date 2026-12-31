using System.ComponentModel;
using System.Threading.Channels;

namespace Ferry.Core;

public enum TransferState { Waiting, Running, Reconnecting, Done, Skipped, Failed, Cancelled }

/// <summary>One file on its way in either direction. Property changes may come from any thread.</summary>
public sealed class TransferJob : INotifyPropertyChanged
{
    long _announced;

    public string Id { get; } = Guid.NewGuid().ToString("N");
    public bool ToPhone { get; init; }
    /// <summary>What to copy from the phone; null when sending to it.</summary>
    public PhoneSource? Source { get; init; }
    /// <summary>Subfolder on the receiving side.</summary>
    public string? Folder { get; init; }
    /// <summary>Put it in the iPhone's Photos library instead of Files.</summary>
    public bool ToPhotos { get; init; }

    public string Name { get; internal set; } = "";
    public long Size { get; internal set; } = -1;
    public long Moved { get; private set; }
    public TransferState State { get; private set; }
    /// <summary>Where it ended up, or why it failed.</summary>
    public string? Note { get; private set; }
    public string? LocalPath { get; internal set; }

    public double Fraction => IsFinished && State != TransferState.Failed ? 1 : Size > 0 ? Math.Min(1, (double)Moved / Size) : 0;
    public bool IsFinished => State is TransferState.Done or TransferState.Skipped or TransferState.Failed or TransferState.Cancelled;

    internal CancellationTokenSource Cancellation { get; set; } = new();
    internal string? PartPath { get; set; }
    internal double Modified { get; set; }

    public event PropertyChangedEventHandler? PropertyChanged;

    internal void MoveTo(long moved)
    {
        Moved = moved;
        if (Environment.TickCount64 - _announced < 100) return;
        Announce();
    }

    internal void Enter(TransferState state, string? note = null)
    {
        State = state;
        Note = note;
        Announce();
    }

    void Announce()
    {
        _announced = Environment.TickCount64;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(null)); // Everything may have changed.
    }
}

/// <summary>Bytes per second over the last couple of seconds.</summary>
public sealed class Speedometer
{
    const int Window = 2000;
    readonly Lock _gate = new();
    readonly Queue<(long At, long Bytes)> _samples = new();
    long _sum;

    public void Add(long bytes)
    {
        lock (_gate)
        {
            _samples.Enqueue((Environment.TickCount64, bytes));
            _sum += bytes;
            Trim();
        }
    }

    public double BytesPerSecond
    {
        get { lock (_gate) { Trim(); return _samples.Count == 0 ? 0 : _sum * 1000.0 / Math.Clamp(Environment.TickCount64 - _samples.Peek().At, 250, Window); } }
    }

    void Trim()
    {
        while (_samples.TryPeek(out var oldest) && Environment.TickCount64 - oldest.At > Window) _sum -= _samples.Dequeue().Bytes;
    }
}

/// <summary>A problem with this PC's disk, as opposed to the connection.</summary>
sealed class DiskException(string message, Exception? inner = null) : Exception(message, inner);

/// <summary>
/// Moves files a few at a time. When the link drops, a job waits and then continues from the
/// byte it had reached, over whichever path comes back first.
/// </summary>
public sealed class TransferQueue : IAsyncDisposable
{
    const int MaxStalls = 6;

    readonly PhoneLink _link;
    readonly Channel<TransferJob> _jobs = Channel.CreateUnbounded<TransferJob>();
    readonly CancellationTokenSource _stop = new();
    readonly Lock _gate = new();
    readonly HashSet<string> _claimed = new(StringComparer.OrdinalIgnoreCase);
    readonly Task _work;

    public TransferQueue(PhoneLink link, string destination, int workers = 3)
    {
        _link = link;
        Destination = destination;
        _work = Task.WhenAll(Enumerable.Range(0, workers).Select(_ => Task.Run(WorkAsync)));
    }

    public string Destination { get; set; }
    public Speedometer Speed { get; } = new();
    public event Action<TransferJob>? Finished;

    public TransferJob Receive(PhoneSource source, string name, long size = -1, string? folder = null) =>
        Add(new TransferJob { Source = source, Name = name, Size = size, Folder = folder });

    public TransferJob Send(string path, string? folder = null, bool toPhotos = false) =>
        Add(new TransferJob { ToPhone = true, Name = Path.GetFileName(path), LocalPath = path, Folder = folder, ToPhotos = toPhotos });

    public void Cancel(TransferJob job)
    {
        if (job.IsFinished) return;
        job.Cancellation.Cancel();
        if (job.State == TransferState.Waiting) Finish(job, TransferState.Cancelled);
    }

    public void Retry(TransferJob job)
    {
        if (job.State is not (TransferState.Failed or TransferState.Cancelled)) return;
        job.Cancellation = new();
        job.Enter(TransferState.Waiting);
        _jobs.Writer.TryWrite(job);
    }

    TransferJob Add(TransferJob job)
    {
        _jobs.Writer.TryWrite(job);
        return job;
    }

    async Task WorkAsync()
    {
        try
        {
            await foreach (var job in _jobs.Reader.ReadAllAsync(_stop.Token))
                if (!job.IsFinished) await RunAsync(job);
        }
        catch (OperationCanceledException) { }
    }

    async Task RunAsync(TransferJob job)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token, job.Cancellation.Token);
        for (int stalls = 0; ;)
        {
            long before = job.Moved;
            try
            {
                await _link.UseAsync(async (phone, ct) =>
                {
                    job.Enter(TransferState.Running);
                    if (job.ToPhone) await SendAsync(job, phone, ct);
                    else await ReceiveAsync(job, phone, ct);
                    return true;
                }, stop.Token);
                return;
            }
            catch (LinkLostException)
            {
                stalls = job.Moved > before ? 0 : stalls + 1;
                if (stalls >= MaxStalls) { Finish(job, TransferState.Failed, "The connection keeps dropping. Try again."); return; }
                job.Enter(TransferState.Reconnecting);
                try { await Task.Delay(300, stop.Token); } catch (OperationCanceledException) { Finish(job, TransferState.Cancelled); return; }
            }
            catch (OperationCanceledException) { Finish(job, TransferState.Cancelled); return; }
            catch (Exception e) { Finish(job, TransferState.Failed, e.Message); return; }
        }
    }

    async Task SendAsync(TransferJob job, PhoneConnection phone, CancellationToken ct)
    {
        FileStream source;
        try { source = new FileStream(job.LocalPath!, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 1 << 16, FileOptions.Asynchronous | FileOptions.SequentialScan); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { throw new DiskException(e.Message, e); }
        await using (source)
        {
            job.Size = source.Length;
            long last = job.Moved;
            var saved = await phone.WriteAsync(job.Id, job.Name, job.Folder, File.GetLastWriteTimeUtc(job.LocalPath!), job.ToPhotos, source, moved =>
            {
                if (moved > last) Speed.Add(moved - last);
                last = moved;
                job.MoveTo(moved);
            }, ct);
            Finish(job, TransferState.Done, saved.SavedTo == "photos" ? "Saved to Photos" : "Saved to Files");
        }
    }

    async Task ReceiveAsync(TransferJob job, PhoneConnection phone, CancellationToken ct)
    {
        var file = await phone.OpenAsync(job.Source!, ct);
        bool changed = job.PartPath is not null && (file.Size != job.Size || file.Modified != job.Modified);
        job.Size = file.Size;
        job.Modified = file.Modified;

        if (job.PartPath is null)
        {
            job.Name = SafeName(file.Name);
            var folder = Path.Combine([Destination, .. (job.Folder ?? "").Split('/', '\\').Where(p => p is not ("" or "." or "..")).Select(SafeName)]);
            if (Claim(folder, job.Name, file.Size) is not { } target)
            {
                await AcknowledgeAsync(job, phone, ct);
                job.LocalPath = Path.Combine(folder, job.Name);
                Finish(job, TransferState.Skipped, "Already on this PC");
                return;
            }
            job.LocalPath = target;
            job.PartPath = target + ".ferrypart";
            changed = true; // A leftover from an earlier run is not trusted.
        }

        try
        {
            CheckSpace(job);
            await using (var disk = new FileStream(job.PartPath, changed ? FileMode.Create : FileMode.OpenOrCreate, FileAccess.Write, FileShare.Read, 1 << 16, FileOptions.Asynchronous))
            {
                long at = disk.Seek(0, SeekOrigin.End);
                job.MoveTo(at);
                await phone.ReadAsync(at, async chunk =>
                {
                    try { await disk.WriteAsync(chunk, ct); }
                    catch (IOException e) { throw new DiskException(e.Message, e); }
                    Speed.Add(chunk.Length);
                    job.MoveTo(at += chunk.Length);
                }, ct);
                if (job.Size < 0) job.Size = at;
            }
            File.Move(job.PartPath, job.LocalPath!, overwrite: true); // The name was claimed as free above.
            Stamp(job.LocalPath!, file);
        }
        catch (Exception e) when (e is UnauthorizedAccessException or DirectoryNotFoundException or FileNotFoundException) { throw new DiskException(e.Message, e); }
        await AcknowledgeAsync(job, phone, ct);
        Finish(job, TransferState.Done);
    }

    /// <summary>Tells the phone that something it sent has arrived, so it can clear it.</summary>
    static async Task AcknowledgeAsync(TransferJob job, PhoneConnection phone, CancellationToken ct)
    {
        if (job.Source is not PhoneSource.Outbox item) return;
        try { await phone.CallAsync<object>(new { op = "done", id = item.Id }, ct); }
        catch (Exception) { } // The file is here. The phone offers it again later and it is then skipped.
    }

    void Finish(TransferJob job, TransferState state, string? note = null)
    {
        if (state != TransferState.Done || job.PartPath is not null)
        {
            lock (_gate) _claimed.Remove(job.LocalPath ?? "");
            if (job.PartPath is not null && state is TransferState.Cancelled or TransferState.Failed)
                try { File.Delete(job.PartPath!); } catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException) { }
            job.PartPath = null;
        }
        job.Enter(state, note);
        Finished?.Invoke(job);
    }

    /// <summary>Reserves a free file name, or returns null when the same file is already there.</summary>
    string? Claim(string folder, string name, long size)
    {
        try { Directory.CreateDirectory(folder); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { throw new DiskException($"Can't use the folder {folder}: {e.Message}", e); }
        lock (_gate)
        {
            for (int n = 1; ; n++)
            {
                var path = Path.Combine(folder, n == 1 ? name : $"{Path.GetFileNameWithoutExtension(name)} ({n}){Path.GetExtension(name)}");
                if (_claimed.Contains(path)) continue;
                var existing = new FileInfo(path);
                if (existing.Exists && existing.Length == size) return null;
                if (existing.Exists || Directory.Exists(path)) continue;
                _claimed.Add(path);
                return path;
            }
        }
    }

    static void CheckSpace(TransferJob job)
    {
        long free;
        try { free = new DriveInfo(Path.GetPathRoot(Path.GetFullPath(job.PartPath!))!).AvailableFreeSpace; }
        catch (Exception e) when (e is ArgumentException or IOException or UnauthorizedAccessException) { return; } // Network folders cannot tell.
        if (job.Size - job.Moved + (50L << 20) > free)
            throw new DiskException($"Not enough space on {Path.GetPathRoot(job.PartPath)} for this file. Free some up or choose another folder.");
    }

    static void Stamp(string path, OpenedFile file)
    {
        try
        {
            if (file.Created > 0) File.SetCreationTimeUtc(path, DateTimeOffset.FromUnixTimeMilliseconds((long)(file.Created * 1000)).UtcDateTime);
            if (file.Modified > 0) File.SetLastWriteTimeUtc(path, DateTimeOffset.FromUnixTimeMilliseconds((long)(file.Modified * 1000)).UtcDateTime);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException) { } // Dates are a nicety.
    }

    /// <summary>Turns a name from the phone into one Windows accepts, without any path in it.</summary>
    public static string SafeName(string name)
    {
        const string forbidden = "<>:\"/\\|?*";
        var clean = new string([.. name.Normalize().Select(c => c < ' ' || forbidden.Contains(c) ? '_' : c)]).TrimEnd(' ', '.');
        var stem = clean.Split('.')[0].Trim().ToUpperInvariant();
        bool reserved = stem is "CON" or "PRN" or "AUX" or "NUL" || (stem.Length == 4 && (stem.StartsWith("COM") || stem.StartsWith("LPT")) && char.IsDigit(stem[3]));
        return clean.Length == 0 ? "file" : reserved ? "_" + clean : clean;
    }

    public async ValueTask DisposeAsync()
    {
        _stop.Cancel();
        try { await _work.WaitAsync(TimeSpan.FromSeconds(3)); } catch (Exception) { }
    }
}
