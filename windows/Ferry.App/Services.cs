using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using System.IO;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using System.Windows;
using Ferry.Core;
using Microsoft.Win32;

namespace Ferry.Desktop;

public abstract class Observable : INotifyPropertyChanged
{
    public event PropertyChangedEventHandler? PropertyChanged;

    protected bool Set<T>(ref T field, T value, [CallerMemberName] string? name = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return false;
        field = value;
        Raise(name);
        return true;
    }

    /// <summary>Null means every property may have changed.</summary>
    protected void Raise(string? name = null) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}

/// <summary>Adds thousands of rows with a single notification.</summary>
public sealed class BulkCollection<T> : ObservableCollection<T>
{
    public void Prepend(IEnumerable<T> items)
    {
        ((List<T>)Items).InsertRange(0, items);
        Reset();
    }

    public void RemoveWhere(Predicate<T> match)
    {
        if (((List<T>)Items).RemoveAll(match) > 0) Reset();
    }

    void Reset()
    {
        OnPropertyChanged(new PropertyChangedEventArgs(nameof(Count)));
        OnCollectionChanged(new NotifyCollectionChangedEventArgs(NotifyCollectionChangedAction.Reset));
    }
}

/// <summary>Choices that survive a restart.</summary>
public sealed class Settings : Observable
{
    sealed record Saved(string? Destination, bool Jpeg, bool Motion, bool ToPhotos);

    public static readonly string Home = Environment.GetEnvironmentVariable("FERRY_HOME")
        ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Ferry");
    static readonly string FilePath = Path.Combine(Home, "settings.json");

    string _destination = Path.Combine(Shell.Downloads, "Ferry");
    bool _jpeg, _motion, _toPhotos = true;

    public string Destination { get => _destination; set { if (Set(ref _destination, value)) Save(); } }
    /// <summary>Copy photos as JPEG instead of the iPhone's HEIC.</summary>
    public bool Jpeg { get => _jpeg; set { if (Set(ref _jpeg, value)) Save(); } }
    /// <summary>Also copy the short video that belongs to a Live Photo.</summary>
    public bool Motion { get => _motion; set { if (Set(ref _motion, value)) Save(); } }
    /// <summary>Pictures and videos sent to the iPhone go into Photos rather than Files.</summary>
    public bool ToPhotos { get => _toPhotos; set { if (Set(ref _toPhotos, value)) Save(); } }

    public static Settings Load()
    {
        var settings = new Settings();
        try
        {
            if (File.Exists(FilePath) && JsonSerializer.Deserialize<Saved>(File.ReadAllText(FilePath)) is { } saved)
                (settings._destination, settings._jpeg, settings._motion, settings._toPhotos) = (saved.Destination ?? settings._destination, saved.Jpeg, saved.Motion, saved.ToPhotos);
        }
        catch (Exception e) when (e is IOException or JsonException) { }
        return settings;
    }

    void Save()
    {
        try
        {
            Directory.CreateDirectory(Home);
            File.WriteAllText(FilePath, JsonSerializer.Serialize(new Saved(_destination, _jpeg, _motion, _toPhotos)));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    /// <summary>Pairing keys are encrypted for this Windows account.</summary>
    public static PairingStore Pairings() => new(
        Path.Combine(Home, "pairing.json"),
        key => ProtectedData.Protect(key, null, DataProtectionScope.CurrentUser),
        key => ProtectedData.Unprotect(key, null, DataProtectionScope.CurrentUser));
}

static class Theme
{
    /// <summary>Uses the Windows light or dark setting and follows it when it changes.</summary>
    public static void Follow(Application app)
    {
        Apply(app);
        SystemEvents.UserPreferenceChanged += (_, e) =>
        {
            if (e.Category == UserPreferenceCategory.General) app.Dispatcher.BeginInvoke(() => Apply(app));
        };
    }

    static void Apply(Application app)
    {
        var wish = Environment.GetEnvironmentVariable("FERRY_THEME");
        bool dark = wish is not null ? wish == "dark"
            : Registry.GetValue(@"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Themes\Personalize", "AppsUseLightTheme", 1) is 0;
        app.Resources.MergedDictionaries[0] = new ResourceDictionary { Source = new Uri($"Themes/{(dark ? "Dark" : "Light")}.xaml", UriKind.Relative) };
    }
}

static partial class Shell
{
    static readonly Guid DownloadsId = new("374DE290-123F-4565-9164-39C4925E467B");

    public static string Downloads
    {
        get
        {
            if (SHGetKnownFolderPath(DownloadsId, 0, 0, out var path) == 0) return path;
            return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");
        }
    }

    /// <summary>Keeps Windows from going to sleep in the middle of a long copy.</summary>
    public static void StayAwake(bool on) => SetThreadExecutionState(0x80000000 | (on ? 1u : 0u));

    public static void Open(string target)
    {
        try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(target) { UseShellExecute = true })?.Dispose(); }
        catch (Exception e) when (e is Win32Exception or IOException) { }
    }

    public static void Reveal(string file) => System.Diagnostics.Process.Start("explorer.exe", $"/select,\"{file}\"")?.Dispose();

    public static void BringToFront(nint window)
    {
        ShowWindow(window, 9);
        SetForegroundWindow(window);
    }

    [LibraryImport("shell32.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static partial int SHGetKnownFolderPath(in Guid id, uint flags, nint token, out string path);

    [LibraryImport("kernel32.dll")]
    private static partial uint SetThreadExecutionState(uint flags);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool ShowWindow(nint window, int command);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetForegroundWindow(nint window);
}

static class Text
{
    public static string Size(long bytes) => bytes switch
    {
        < 0 => "",
        < 1024 => $"{bytes} bytes",
        < 1024 * 1024 => $"{bytes / 1024.0:0} KB",
        < 1024L * 1024 * 1024 => $"{bytes / 1048576.0:0.0} MB",
        _ => $"{bytes / 1073741824.0:0.0} GB",
    };

    public static string Count(int n, string one, string many) => n == 1 ? $"1 {one}" : $"{n:N0} {many}";

    public static DateTime Local(double unixSeconds) => DateTimeOffset.FromUnixTimeMilliseconds((long)(unixSeconds * 1000)).LocalDateTime;
}
