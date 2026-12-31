using System.IO;
using System.Net;
using System.Windows.Threading;
using Ferry.Core;
using Ferry.Core.Transport;

namespace Ferry.Desktop;

public sealed class TransferRow : Observable
{
    public TransferRow(TransferJob job)
    {
        Job = job;
        job.PropertyChanged += (_, _) => Raise();
    }

    public TransferJob Job { get; }
    public string Name => Job.Name;
    public string Arrow => Job.ToPhone ? "\uE898" : "\uE896";
    public double Fraction => Job.Fraction;
    public bool IsRunning => Job.State is TransferState.Running or TransferState.Reconnecting;
    public bool IsFailed => Job.State == TransferState.Failed;
    public bool CanCancel => !Job.IsFinished;
    public bool CanRetry => Job.State is TransferState.Failed or TransferState.Cancelled;
    public bool CanShow => !Job.ToPhone && Job.State is TransferState.Done or TransferState.Skipped;
    public string Detail => Job.State switch
    {
        TransferState.Waiting => "Waiting",
        TransferState.Running => Job.Size > 0 ? $"{Text.Size(Job.Moved)} of {Text.Size(Job.Size)}" : Text.Size(Job.Moved),
        TransferState.Reconnecting => "Waiting for the iPhone, then it continues here",
        TransferState.Cancelled => "Cancelled",
        TransferState.Failed => Job.Note ?? "Failed",
        _ => Job.Size >= 0 ? $"{Text.Size(Job.Size)}, {Job.Note ?? "copied to this PC"}" : Job.Note ?? "Copied",
    };
}

public sealed class TransfersViewModel : Observable
{
    readonly TransferQueue _queue;
    List<TransferJob> _batch = [];
    int _item;

    public TransfersViewModel(TransferQueue queue) => _queue = queue;

    public BulkCollection<TransferRow> Rows { get; } = [];
    public bool IsMoving { get; private set; }
    public bool ToPhone { get; private set; }
    public double Progress { get; private set; }
    public int Active { get; private set; }
    public bool HasActive => Active > 0;
    public bool IsEmpty => Rows.Count == 0;
    public string Summary { get; private set; } = "";
    public PcActivity? Activity => IsMoving ? new(ToPhone, Progress, _item, _batch.Count, _queue.Speed.BytesPerSecond) : null;
    public event Action<string>? BatchFinished;

    public void Add(IReadOnlyCollection<TransferJob> jobs)
    {
        if (jobs.Count == 0) return;
        if (_batch.All(j => j.IsFinished)) _batch = [];
        _batch.AddRange(jobs);
        Rows.Prepend(jobs.Select(j => new TransferRow(j)));
        Update();
    }

    /// <summary>Called a few times a second to refresh the totals.</summary>
    public void Update()
    {
        bool wasBusy = Active > 0;
        int finished = 0, running = 0;
        double sum = 0;
        TransferJob? next = null;
        foreach (var job in _batch)
        {
            if (job.IsFinished) { finished++; sum++; continue; }
            next ??= job;
            sum += job.Fraction;
            if (job.State == TransferState.Running) running++;
        }
        Active = _batch.Count - finished;
        IsMoving = running > 0;
        if (next is not null) ToPhone = next.ToPhone;
        Progress = _batch.Count == 0 ? 0 : sum / _batch.Count;
        _item = Math.Min(finished + 1, _batch.Count);
        double speed = _queue.Speed.BytesPerSecond;
        Summary = Active == 0 ? "" : IsMoving
            ? $"{(ToPhone ? "Sending" : "Copying")} {_item:N0} of {_batch.Count:N0}{(speed > 50_000 ? $", {speed / 1e6:0.0} MB/s" : "")}"
            : $"{Text.Count(Active, "transfer", "transfers")} waiting";
        Raise();
        if (wasBusy != Active > 0) Shell.StayAwake(Active > 0);
        if (wasBusy && Active == 0) BatchFinished?.Invoke(Report());
    }

    string Report()
    {
        int failed = _batch.Count(j => j.State == TransferState.Failed);
        int here = _batch.Count(j => !j.ToPhone && j.State == TransferState.Done), there = _batch.Count(j => j.ToPhone && j.State == TransferState.Done);
        int skipped = _batch.Count(j => j.State == TransferState.Skipped);
        var parts = new List<string>();
        if (here > 0) parts.Add($"{Text.Count(here, "item", "items")} copied to this PC");
        if (there > 0) parts.Add($"{Text.Count(there, "item", "items")} sent to the iPhone");
        if (skipped > 0) parts.Add($"{skipped:N0} already here");
        if (failed > 0) parts.Add($"{failed:N0} failed, see Transfers");
        return string.Join(", ", parts);
    }

    public void ClearFinished()
    {
        Rows.RemoveWhere(r => r.Job.IsFinished);
        Raise(nameof(IsEmpty));
    }

    public void CancelAll()
    {
        foreach (var job in _batch) _queue.Cancel(job);
    }
}

public sealed class MainViewModel : Observable, IAsyncDisposable
{
    static readonly HashSet<string> Media = new(StringComparer.OrdinalIgnoreCase) { ".jpg", ".jpeg", ".png", ".heic", ".heif", ".gif", ".tif", ".tiff", ".dng", ".webp", ".mov", ".mp4", ".m4v" };

    readonly Dispatcher _ui = Dispatcher.CurrentDispatcher;
    readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromMilliseconds(250) };
    readonly PairingStore _pairings = Settings.Pairings();
    readonly HashSet<string> _outbox = [];
    LinkStatus _status = new();
    DateTime _lostAt = DateTime.MinValue, _noticeUntil;
    string? _loadedPhone, _notice;
    int _tab;
    bool _showSettings;

    public MainViewModel()
    {
        var usb = Environment.GetEnvironmentVariable("FERRY_USBMUX") is { } address ? new UsbMux(IPEndPoint.Parse(address)) : null;
        Link = new PhoneLink(_pairings, usb);
        Queue = new TransferQueue(Link, Settings.Destination);
        Photos = new PhotosViewModel(Link);
        Files = new FilesViewModel(Link);
        Transfers = new TransfersViewModel(Queue);
        Transfers.BatchFinished += Say;
        Settings.PropertyChanged += (_, _) => Queue.Destination = Settings.Destination;
        Link.StatusChanged += s => _ui.BeginInvoke(() => Apply(s));
        Link.EventReceived += e => _ui.BeginInvoke(() => Hear(e));
        _timer.Tick += (_, _) => Tick();
        _timer.Start();
        Link.Start();
    }

    public Settings Settings { get; } = Settings.Load();
    public PhoneLink Link { get; }
    public TransferQueue Queue { get; }
    public PhotosViewModel Photos { get; }
    public FilesViewModel Files { get; }
    public TransfersViewModel Transfers { get; }

    // The picture and words at the top

    public bool IsConnected => _status.State == LinkState.Connected;
    public LinkKind Kind => IsConnected ? _status.Kind : LinkKind.None;
    public string PcLabel => Environment.MachineName;
    public string PhoneLabel => _status.Phone is not { } phone || !IsConnected ? "iPhone"
        : phone.Battery >= 0 ? $"{phone.Model}, {phone.Battery:P0}{(phone.Charging ? " charging" : "")}" : phone.Model;
    public string Title => _status.State switch
    {
        LinkState.Connected => _status.Kind == LinkKind.Cable ? "Connected by cable" : "Connected over Wi-Fi",
        LinkState.Pairing => "Compare the codes",
        LinkState.Declined => "Pairing was declined",
        LinkState.AppClosed => "iPhone plugged in",
        _ => "Looking for your iPhone",
    };
    public string Subtitle => Transfers.HasActive ? Transfers.Summary : _status.State switch
    {
        LinkState.Connected => $"{_status.Phone!.System}, {Text.Size(_status.Phone.FreeBytes)} free",
        LinkState.Pairing => "Your iPhone shows a code too",
        LinkState.Declined => "Nothing was shared",
        LinkState.AppClosed => "Open Ferry on it to begin",
        _ => "Plug it in, or join the same Wi-Fi",
    };

    // What the space below shows while there is no phone

    public bool ShowStart => !IsTransfers && !IsConnected && (_loadedPhone is null || _status.State is LinkState.Pairing or LinkState.Declined || DateTime.UtcNow - _lostAt > TimeSpan.FromSeconds(6));
    public bool ShowSteps => _status.State is LinkState.Searching or LinkState.AppClosed;
    public bool ShowCode => _status.State == LinkState.Pairing;
    public bool ShowConfirm => ShowCode && _status.ConfirmHere;
    public bool ShowDeclined => _status.State == LinkState.Declined;
    public bool ShowDriverHelp => ShowSteps && !_status.CableReady;
    public bool IsPluggedIn => _status.State == LinkState.AppClosed;
    public string[] Digits => _status.Code is { } code ? [.. code.Select(c => c.ToString())] : [];
    public IReadOnlyList<NearbyPhone> Nearby => _status.Nearby;
    public bool HasNearby => ShowSteps && _status.Nearby.Count > 0;

    // Tabs

    public bool IsPhotos { get => _tab == 0; set { if (value) Go(0); } }
    public bool IsFiles { get => _tab == 1; set { if (value) Go(1); } }
    public bool IsTransfers { get => _tab == 2; set { if (value) Go(2); } }
    public bool ShowPhotos => IsPhotos && !ShowStart;
    public bool ShowFiles => IsFiles && !ShowStart;

    void Go(int tab)
    {
        _tab = tab;
        if (tab == 1 && IsConnected) _ = Files.ReloadAsync();
        Raise();
    }

    public bool ShowSettings { get => _showSettings; set { Set(ref _showSettings, value); Raise(nameof(PairedPhones)); } }
    public IReadOnlyList<PairedPhone> PairedPhones => [.. _pairings.Phones];
    public bool HasPairedPhones => _pairings.Phones.Count > 0;

    /// <summary>A short message at the bottom of the window.</summary>
    public string? Notice { get => _notice; private set { Set(ref _notice, value); Raise(nameof(HasNotice)); } }
    public bool HasNotice => Notice is not null;

    void Say(string message)
    {
        if (message.Length == 0) return;
        Notice = message;
        _noticeUntil = DateTime.UtcNow.AddSeconds(8);
    }

    void Tick()
    {
        Transfers.Update();
        Link.Activity = Transfers.Activity;
        if (HasNotice && DateTime.UtcNow > _noticeUntil) Notice = null;
        Raise(nameof(Subtitle));
        Raise(nameof(ShowStart));
        Raise(nameof(ShowPhotos));
        Raise(nameof(ShowFiles));
    }

    void Apply(LinkStatus status)
    {
        bool wasConnected = IsConnected;
        if (wasConnected && status.State != LinkState.Connected) _lostAt = DateTime.UtcNow;
        _status = status;
        if (status.State == LinkState.Connected && !wasConnected) _ = LoadAsync();
        Raise();
    }

    async Task LoadAsync()
    {
        var phone = _pairings.Phones[0].Id;
        if (_loadedPhone != phone)
        {
            Photos.Clear();
            Files.Clear();
            _outbox.Clear();
            _loadedPhone = phone;
            Raise();
        }
        // After a short drop the lists are still good; the phone announces changes itself.
        if (!Photos.IsLoaded) await Photos.LoadAsync(_status.Phone?.PhotoAccess ?? "full");
        if (!Files.IsLoaded) await Files.OpenAsync("");
    }

    async void Hear(PhoneEvent message)
    {
        switch (message.Event)
        {
            case "outbox":
                var jobs = (message.Items ?? []).Where(i => _outbox.Add(i.Id)).Select(i => Queue.Receive(new PhoneSource.Outbox(i.Id), i.Name, i.Size)).ToList();
                if (jobs.Count == 0) return;
                Transfers.Add(jobs);
                Say($"Receiving {Text.Count(jobs.Count, "item", "items")} from the iPhone");
                break;
            case "photos":
                var info = await Try(() => Link.UseAsync((p, ct) => p.CallAsync<PhoneInfo>(new { op = "info" }, ct), CancellationToken.None));
                if (!Photos.IsLoading) await Photos.LoadAsync(info?.PhotoAccess ?? "full");
                break;
            case "files":
                await Files.ReloadAsync();
                break;
        }
    }

    static async Task<T?> Try<T>(Func<Task<T>> work) where T : class
    {
        try { return await work(); }
        catch (Exception e) when (e is LinkLostException or PhoneException) { return null; }
    }

    public void CopyPhotos()
    {
        var jobs = new List<TransferJob>();
        foreach (var tile in Photos.Selected.ToList())
        {
            var name = $"{(tile.IsVideo ? "Video" : "Photo")} from {tile.Taken:d MMMM yyyy, HH:mm}"; // The real name arrives with the file.
            jobs.Add(Queue.Receive(new PhoneSource.Photo(tile.Asset.Id, Jpeg: Settings.Jpeg && !tile.IsVideo), name));
            if (Settings.Motion && tile.Asset.Kind == "live") jobs.Add(Queue.Receive(new PhoneSource.Photo(tile.Asset.Id, Motion: true), name));
        }
        Transfers.Add(jobs);
        Photos.ClearSelection();
    }

    public async Task CopyFilesAsync(IEnumerable<FileRow> rows)
    {
        var files = await Try(() => Files.CollectAsync(rows));
        Transfers.Add([.. (files ?? []).Select(f => Queue.Receive(new PhoneSource.File(f.File.FullPath), f.File.Name, f.File.Size, f.Folder))]);
    }

    /// <summary>Sends files and whole folders to the iPhone. They wait if no phone is connected.</summary>
    public void Send(IEnumerable<string> paths)
    {
        var target = IsFiles ? Files.FolderPath : "";
        var jobs = new List<TransferJob>();
        foreach (var path in paths)
        {
            if (File.Exists(path)) { jobs.Add(Queue.Send(path, target, Settings.ToPhotos && Media.Contains(Path.GetExtension(path)))); continue; }
            if (!Directory.Exists(path)) continue;
            var options = new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true }; // Skips hidden and system files by default.
            foreach (var file in Directory.EnumerateFiles(path, "*", options))
            {
                var inside = Path.Combine(Path.GetFileName(path), Path.GetDirectoryName(Path.GetRelativePath(path, file)) ?? "").Replace('\\', '/').TrimEnd('/');
                jobs.Add(Queue.Send(file, target.Length == 0 ? inside : $"{target}/{inside}"));
            }
        }
        Transfers.Add(jobs);
        if (jobs.Count == 0) Say("There was nothing to send in there");
        else if (!IsConnected) Say($"{Text.Count(jobs.Count, "item", "items")} will go as soon as the iPhone is connected");
    }

    /// <summary>Accepts an address with or without a port. Returns false when it is not an address.</summary>
    public bool ConnectTo(string address)
    {
        if (!IPEndPoint.TryParse(address.Trim(), out var end)) return false;
        Link.Connect(end.Port == 0 ? new IPEndPoint(end.Address, Protocol.Port) : end);
        ShowSettings = false;
        return true;
    }

    public void Forget(PairedPhone phone)
    {
        Link.Forget(phone.Id);
        if (_loadedPhone == phone.Id) _loadedPhone = null;
        Raise();
    }

    public async ValueTask DisposeAsync()
    {
        _timer.Stop();
        Shell.StayAwake(false);
        await Queue.DisposeAsync();
        await Link.DisposeAsync();
    }
}
