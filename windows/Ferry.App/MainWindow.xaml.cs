using System.ComponentModel;
using System.IO;
using System.Net;
using System.Windows;
using System.Windows.Input;
using Ferry.Core;
using Ferry.Core.Transport;
using Microsoft.Win32;

namespace Ferry.Desktop;

public partial class MainWindow : Window
{
    readonly MainViewModel _model = new();
    bool _closing;

    public MainWindow()
    {
        DataContext = _model;
        InitializeComponent();
        _model.PropertyChanged += (_, _) => UpdateBar();
        _model.Photos.PropertyChanged += (_, _) => UpdateBar();
        UpdateBar();
    }

    static T Item<T>(object sender) => (T)((FrameworkElement)sender).DataContext;

    /// <summary>The bar at the bottom offers to copy what is selected, or else to send something.</summary>
    void UpdateBar()
    {
        int selected = _model.ShowPhotos ? _model.Photos.SelectedCount : _model.ShowFiles ? FileList.SelectedItems.Count : 0;
        CopyBar.Visibility = selected > 0 ? Visibility.Visible : Visibility.Collapsed;
        SendBar.Visibility = selected > 0 ? Visibility.Collapsed : Visibility.Visible;
        CopyHint.Text = $"{selected:N0} selected";
        SendHint.Text = _model.Notice ?? "Drop files anywhere in this window to send them to your iPhone";
    }

    // Photos

    void OnGridSize(object sender, SizeChangedEventArgs e) => _model.Photos.Layout(e.NewSize.Width - Grid.Padding.Left - Grid.Padding.Right - 14);
    void OnPhoto(object sender, RoutedEventArgs e) => _model.Photos.Clicked(Item<PhotoTile>(sender), Keyboard.Modifiers.HasFlag(ModifierKeys.Shift));
    void OnMonth(object sender, RoutedEventArgs e) => _model.Photos.ToggleMonth(Item<PhotoRow>(sender));
    void OnSelectAll(object sender, RoutedEventArgs e) => _model.Photos.SelectAll();

    // Files

    void OnFileSelection(object sender, RoutedEventArgs e) => UpdateBar();
    async void OnUp(object sender, RoutedEventArgs e) => await _model.Files.UpAsync();

    async void OnFileOpen(object sender, MouseButtonEventArgs e)
    {
        if ((e.OriginalSource as FrameworkElement)?.DataContext is FileRow { IsFolder: true } folder) await _model.Files.OpenAsync(folder.FullPath);
    }

    // The bar at the bottom

    async void OnCopy(object sender, RoutedEventArgs e)
    {
        if (_model.ShowPhotos) { _model.CopyPhotos(); return; }
        var rows = FileList.SelectedItems.Cast<FileRow>().ToList();
        FileList.UnselectAll();
        await _model.CopyFilesAsync(rows);
    }

    void OnClearSelection(object sender, RoutedEventArgs e)
    {
        _model.Photos.ClearSelection();
        FileList.UnselectAll();
    }

    void OnChooseFiles(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog { Multiselect = true, Title = "Send to iPhone" };
        if (dialog.ShowDialog(this) == true) _model.Send(dialog.FileNames);
    }

    // Transfers

    void OnCancel(object sender, RoutedEventArgs e) => _model.Queue.Cancel(Item<TransferRow>(sender).Job);
    void OnCancelAll(object sender, RoutedEventArgs e) => _model.Transfers.CancelAll();
    void OnClearFinished(object sender, RoutedEventArgs e) => _model.Transfers.ClearFinished();

    void OnRetry(object sender, RoutedEventArgs e)
    {
        var job = Item<TransferRow>(sender).Job;
        _model.Transfers.Rows.RemoveWhere(r => r.Job == job);
        _model.Queue.Retry(job);
        _model.Transfers.Add([job]);
    }

    void OnShow(object sender, RoutedEventArgs e)
    {
        if (Item<TransferRow>(sender).Job.LocalPath is { } path) Shell.Reveal(path);
    }

    // Connecting

    void OnConnectNearby(object sender, RoutedEventArgs e)
    {
        var phone = Item<NearbyPhone>(sender);
        _model.Link.Connect(new IPEndPoint(phone.Address, phone.Port));
    }

    void OnCodesMatch(object sender, RoutedEventArgs e) => _model.Link.AnswerPairing(true);
    void OnCodesDiffer(object sender, RoutedEventArgs e) => _model.Link.AnswerPairing(false);
    void OnTryAgain(object sender, RoutedEventArgs e) => _model.Link.TryAgain();
    void OnGetDriver(object sender, RoutedEventArgs e) => Shell.Open("https://apps.microsoft.com/detail/9np83lwlpz9k");

    // Settings

    void OnSettings(object sender, RoutedEventArgs e) => _model.ShowSettings = !_model.ShowSettings;
    void OnCloseSettings(object sender, MouseButtonEventArgs e) => _model.ShowSettings = false;
    void OnForget(object sender, RoutedEventArgs e) => _model.Forget(Item<PairedPhone>(sender));

    void OnConnectAddress(object sender, RoutedEventArgs e)
    {
        if (!_model.ConnectTo(Address.Text)) MessageBox.Show(this, "That is not an address. It looks like 192.168.1.23.", "Ferry");
    }

    void OnOpenFolder(object sender, RoutedEventArgs e)
    {
        try { Directory.CreateDirectory(_model.Settings.Destination); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            MessageBox.Show(this, $"Can't open {_model.Settings.Destination}. Choose another folder in Settings.", "Ferry");
            return;
        }
        Shell.Open(_model.Settings.Destination);
    }

    void OnChangeFolder(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFolderDialog { Title = "Copies from the iPhone go to", InitialDirectory = _model.Settings.Destination };
        if (dialog.ShowDialog(this) == true) _model.Settings.Destination = dialog.FolderName;
    }

    // Drag and drop, keys, window

    void OnDrag(object sender, DragEventArgs e)
    {
        bool files = e.Data.GetDataPresent(DataFormats.FileDrop);
        e.Effects = files ? DragDropEffects.Copy : DragDropEffects.None;
        DropVeil.Visibility = files ? Visibility.Visible : Visibility.Collapsed;
        e.Handled = true;
    }

    void OnDragLeave(object sender, DragEventArgs e) => DropVeil.Visibility = Visibility.Collapsed;

    void OnDrop(object sender, DragEventArgs e)
    {
        DropVeil.Visibility = Visibility.Collapsed;
        if (e.Data.GetData(DataFormats.FileDrop) is string[] paths) _model.Send(paths);
    }

    void OnKey(object sender, KeyEventArgs e)
    {
        if (e.OriginalSource is System.Windows.Controls.TextBox) return;
        if (e.Key == Key.A && Keyboard.Modifiers == ModifierKeys.Control && _model.ShowPhotos) { _model.Photos.SelectAll(); e.Handled = true; }
        if (e.Key == Key.Escape)
        {
            if (_model.ShowSettings) _model.ShowSettings = false;
            else OnClearSelection(sender, e);
        }
    }

    void OnMinimize(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;
    void OnMaximize(object sender, RoutedEventArgs e) => WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
    void OnClose(object sender, RoutedEventArgs e) => Close();

    void OnStateChanged(object? sender, EventArgs e)
    {
        bool full = WindowState == WindowState.Maximized;
        Root.Margin = full ? new Thickness(8) : default; // Windows places a maximized window slightly past the screen edge.
        MaximizeButton.Content = full ? "\uE923" : "\uE922";
    }

    protected override async void OnClosing(CancelEventArgs e)
    {
        base.OnClosing(e);
        if (_closing) return;
        if (_model.Transfers.HasActive && MessageBox.Show(this, $"{_model.Transfers.Active:N0} transfers are not finished. Close anyway?", "Ferry", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
        {
            e.Cancel = true;
            return;
        }
        e.Cancel = true;
        _closing = true;
        Hide();
        await _model.DisposeAsync();
        Close();
    }
}
