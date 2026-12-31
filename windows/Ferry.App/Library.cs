using System.IO;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Ferry.Core;

namespace Ferry.Desktop;

/// <summary>One photo or video in the grid. Its picture is fetched the first time it is on screen.</summary>
public sealed class PhotoTile(PhoneAsset asset, ThumbnailLoader loader) : Observable
{
    ImageSource? _image;
    bool _isSelected;

    public PhoneAsset Asset { get; } = asset;
    public DateTime Taken { get; } = Text.Local(asset.Taken);
    public bool IsVideo => Asset.Kind == "video";
    public bool HasBadge => Asset.Kind != "photo";
    public string Badge => IsVideo ? TimeSpan.FromSeconds(Math.Round(Asset.Seconds)).ToString(Asset.Seconds >= 3600 ? @"h\:mm\:ss" : @"m\:ss") : "Live";
    public string Label => $"{(IsVideo ? "Video" : "Photo")}, {Taken:g}";

    public bool IsSelected { get => _isSelected; set { if (Set(ref _isSelected, value)) SelectionChanged?.Invoke(); } }
    public ImageSource? Image
    {
        get { if (_image is null) loader.Request(this); return _image; }
        internal set => Set(ref _image, value);
    }

    internal bool Requested { get; set; }
    internal Action? SelectionChanged { get; set; }
}

/// <summary>Fetches thumbnails, newest request first, and lets go of old ones.</summary>
public sealed class ThumbnailLoader
{
    const int Workers = 4, MaxWaiting = 300, MaxLoaded = 1500, Pixels = 260;

    readonly PhoneLink _link;
    readonly Dispatcher _ui = Dispatcher.CurrentDispatcher;
    readonly LinkedList<PhotoTile> _waiting = [];
    readonly Queue<PhotoTile> _loaded = [];
    readonly SemaphoreSlim _ready = new(0);

    public ThumbnailLoader(PhoneLink link)
    {
        _link = link;
        for (int i = 0; i < Workers; i++) _ = Task.Run(WorkAsync);
    }

    public void Request(PhotoTile tile)
    {
        lock (_waiting)
        {
            if (tile.Requested) return;
            tile.Requested = true;
            _waiting.AddFirst(tile);
            if (_waiting.Count > MaxWaiting)
            {
                _waiting.Last!.Value.Requested = false; // Scrolled far past; it asks again when it comes back.
                _waiting.RemoveLast();
                return;
            }
        }
        _ready.Release();
    }

    async Task WorkAsync()
    {
        while (true)
        {
            await _ready.WaitAsync();
            PhotoTile tile;
            lock (_waiting)
            {
                if (_waiting.First is not { } first) continue;
                tile = first.Value;
                _waiting.RemoveFirst();
            }
            for (bool again = true; again;)
            {
                again = false;
                try
                {
                    var bytes = await _link.UseAsync((phone, ct) => phone.ThumbnailAsync(tile.Asset.Id, Pixels, ct), CancellationToken.None);
                    var image = Decode(bytes);
                    await _ui.InvokeAsync(() => Show(tile, image), DispatcherPriority.Background);
                }
                catch (LinkLostException) { again = true; await Task.Delay(500); }
                catch (Exception) { } // No picture for this one; it can still be copied.
            }
        }
    }

    void Show(PhotoTile tile, ImageSource image)
    {
        tile.Image = image;
        _loaded.Enqueue(tile);
        if (_loaded.Count <= MaxLoaded) return;
        var old = _loaded.Dequeue();
        lock (_waiting) old.Requested = false;
        old.Image = null;
    }

    static BitmapImage Decode(byte[] bytes)
    {
        var image = new BitmapImage();
        image.BeginInit();
        image.CacheOption = BitmapCacheOption.OnLoad;
        image.StreamSource = new MemoryStream(bytes);
        image.EndInit();
        image.Freeze();
        return image;
    }
}

/// <summary>A month heading or a row of photos: the grid is a long list of these.</summary>
public sealed class PhotoRow : Observable
{
    double _tileSize;
    public string? Month { get; init; }
    public string? MonthCount { get; init; }
    public bool IsHeading => Month is not null;
    public PhotoTile[] Tiles { get; init; } = [];
    public double TileSize { get => _tileSize; set => Set(ref _tileSize, value); }
}

public sealed class PhotosViewModel(PhoneLink link) : Observable
{
    const double Gap = 6, Wanted = 138;

    readonly ThumbnailLoader _loader = new(link);
    List<PhotoTile> _all = [];
    PhotoTile[] _shown = [];
    string _filter = "all";
    string? _message;
    int _columns = 6, _anchor = -1, _selected;
    double _tileSize = Wanted;
    bool _isLoading, _quiet;

    public IReadOnlyList<PhotoRow> Rows { get; private set; } = [];
    public bool IsLoaded { get; private set; }
    public bool IsLoading { get => _isLoading; private set => Set(ref _isLoading, value); }
    public string? Message { get => _message; private set { Set(ref _message, value); Raise(nameof(HasMessage)); } }
    public bool HasMessage => Message is not null;
    public string CountText => IsLoading && _all.Count == 0 ? "Loading…" : Text.Count(_shown.Length, "item", "items");
    public int SelectedCount { get => _selected; private set => Set(ref _selected, value); }
    public IEnumerable<PhotoTile> Selected => _all.Where(t => t.IsSelected);
    public bool All { get => _filter == "all"; set { if (value) Filter("all"); } }
    public bool OnlyPhotos { get => _filter == "photos"; set { if (value) Filter("photos"); } }
    public bool OnlyVideos { get => _filter == "videos"; set { if (value) Filter("videos"); } }

    Task<string> AccessAsync() => link.UseAsync(async (phone, ct) => (await phone.CallAsync<PhoneInfo>(new { op = "info" }, ct)).PhotoAccess, CancellationToken.None);

    public async Task LoadAsync()
    {
        IsLoading = true;
        Raise(nameof(CountText));
        try
        {
            var access = await AccessAsync();
            bool asks = access == "ask"; // iOS asks when the first page is requested, and that request waits for the answer.
            if (asks) Message = "Look at your iPhone and allow Ferry to see your photos.";
            var known = _all.ToDictionary(t => t.Asset.Id);
            var tiles = new List<PhotoTile>();
            int total = 1;
            while (tiles.Count < total)
            {
                int offset = tiles.Count;
                var page = await link.UseAsync((phone, ct) => phone.CallAsync<PhotoPage>(new { op = "photos", offset, limit = 1000 }, ct), CancellationToken.None);
                total = page.Total;
                if (page.Items.Length == 0) break;
                foreach (var asset in page.Items)
                    tiles.Add(known.TryGetValue(asset.Id, out var old) ? old : new PhotoTile(asset, _loader) { SelectionChanged = CountSelection });
                if (!IsLoaded) { _all = tiles; Rebuild(); } // Show the first page right away.
            }
            _all = tiles;
            IsLoaded = true;
            if (asks) access = await AccessAsync();
            Message = access switch
            {
                "denied" => "Ferry can't see your photos. On the iPhone, open Settings, find Ferry under Apps, tap Photos and choose Full Access.",
                "limited" => "You are seeing only the photos you picked for Ferry. For all of them, choose Full Access in the iPhone's Settings under Apps, Ferry, Photos.",
                _ => tiles.Count == 0 ? "There are no photos on this iPhone." : null,
            };
        }
        catch (PhoneException e) { Message = e.Message; }
        catch (LinkLostException) { } // Loading starts again with the next connection.
        finally
        {
            IsLoading = false;
            Rebuild();
            CountSelection();
        }
    }

    /// <summary>Fits as many columns as the width allows.</summary>
    public void Layout(double width)
    {
        int columns = Math.Max(3, (int)((width + Gap) / (Wanted + Gap)));
        double size = Math.Floor((width - Gap * (columns - 1)) / columns);
        if (columns == _columns && Math.Abs(size - _tileSize) < 1) return;
        _tileSize = size;
        if (columns != _columns) { _columns = columns; Rebuild(); }
        else foreach (var row in Rows) row.TileSize = size;
    }

    void Filter(string filter)
    {
        _filter = filter;
        Rebuild();
    }

    void Rebuild()
    {
        _shown = [.. _all.Where(t => _filter == "all" || t.IsVideo == (_filter == "videos"))];
        _anchor = -1;
        var rows = new List<PhotoRow>();
        for (int i = 0; i < _shown.Length;)
        {
            var month = new DateTime(_shown[i].Taken.Year, _shown[i].Taken.Month, 1);
            int end = i;
            while (end < _shown.Length && _shown[end].Taken.Year == month.Year && _shown[end].Taken.Month == month.Month) end++;
            rows.Add(new PhotoRow { Month = month.ToString("MMMM yyyy"), MonthCount = Text.Count(end - i, "item", "items"), Tiles = _shown[i..end] });
            for (; i < end; i += _columns) rows.Add(new PhotoRow { Tiles = _shown[i..Math.Min(i + _columns, end)], TileSize = _tileSize });
            i = end;
        }
        Rows = rows;
        Raise();
    }

    /// <summary>Shift-click selects everything since the last click.</summary>
    public void Clicked(PhotoTile tile, bool extend)
    {
        int index = Array.IndexOf(_shown, tile);
        if (extend && _anchor >= 0) Select(_shown[Math.Min(_anchor, index)..(Math.Max(_anchor, index) + 1)], tile.IsSelected);
        _anchor = index;
    }

    public void ToggleMonth(PhotoRow row) => Select(row.Tiles, !row.Tiles.All(t => t.IsSelected));

    public void SelectAll() => Select(_shown, true);

    public void ClearSelection() => Select(_all, false);

    void Select(IEnumerable<PhotoTile> tiles, bool on)
    {
        _quiet = true;
        foreach (var tile in tiles) tile.IsSelected = on;
        _quiet = false;
        CountSelection();
    }

    void CountSelection()
    {
        if (!_quiet) SelectedCount = _all.Count(t => t.IsSelected);
    }

    public void Clear()
    {
        _all = [];
        IsLoaded = false;
        Message = null;
        Rebuild();
        CountSelection();
    }
}

public sealed record FileRow(string Name, bool IsFolder, long Size, double Modified, string FullPath)
{
    public string Details => IsFolder ? "Folder" : Text.Size(Size);
    public string Date => Text.Local(Modified).ToString("d MMM yyyy, HH:mm");
    public string Glyph => IsFolder ? "\uE8B7" : Path.GetExtension(Name).ToLowerInvariant() switch
    {
        ".jpg" or ".jpeg" or ".png" or ".heic" or ".gif" or ".webp" => "\uE8B9",
        ".mov" or ".mp4" or ".m4v" or ".mkv" or ".avi" => "\uE714",
        ".mp3" or ".m4a" or ".wav" or ".aac" or ".flac" => "\uE8D6",
        _ => "\uE8A5",
    };
}

/// <summary>The app's own folder on the iPhone, the one the Files app shows as Ferry.</summary>
public sealed class FilesViewModel(PhoneLink link) : Observable
{
    public string FolderPath { get; private set; } = "";
    public IReadOnlyList<FileRow> Items { get; private set; } = [];
    public bool CanGoUp => FolderPath.Length > 0;
    public string Heading => FolderPath.Length == 0 ? "Ferry folder on the iPhone" : FolderPath.Replace("/", "  ›  ");
    public bool IsLoaded { get; private set; }
    public bool IsEmpty => IsLoaded && Items.Count == 0;

    public async Task OpenAsync(string path)
    {
        try
        {
            Items = await ListAsync(path);
            FolderPath = path;
            IsLoaded = true;
        }
        catch (PhoneException) when (path.Length > 0) { await OpenAsync(""); return; } // The folder is gone.
        catch (Exception e) when (e is LinkLostException or PhoneException) { }
        Raise();
    }

    public Task ReloadAsync() => OpenAsync(FolderPath);

    public Task UpAsync() => OpenAsync(FolderPath.Contains('/') ? FolderPath[..FolderPath.LastIndexOf('/')] : "");

    /// <summary>Every file in the chosen rows, looking into folders, with the subfolder to recreate on the PC.</summary>
    public async Task<List<(FileRow File, string Folder)>> CollectAsync(IEnumerable<FileRow> rows, string folder = "")
    {
        var files = new List<(FileRow, string)>();
        foreach (var row in rows)
        {
            if (!row.IsFolder) { files.Add((row, folder)); continue; }
            files.AddRange(await CollectAsync(await ListAsync(row.FullPath), folder.Length == 0 ? row.Name : $"{folder}/{row.Name}"));
        }
        return files;
    }

    async Task<FileRow[]> ListAsync(string path)
    {
        var folder = await link.UseAsync((phone, ct) => phone.CallAsync<PhoneFolder>(new { op = "files", path }, ct), CancellationToken.None);
        return [.. folder.Items.Select(f => new FileRow(f.Name, f.Folder, f.Size, f.Modified, path.Length == 0 ? f.Name : $"{path}/{f.Name}"))];
    }

    public void Clear()
    {
        (FolderPath, Items, IsLoaded) = ("", [], false);
        Raise();
    }
}
