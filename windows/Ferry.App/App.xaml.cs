using System.Diagnostics;
using System.IO;
using System.Windows;

namespace Ferry.Desktop;

public partial class App : Application
{
    Mutex? _single;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        _single = new Mutex(true, "Ferry " + Settings.Home.Replace('\\', '/'), out bool first);
        if (!first)
        {
            using var me = Process.GetCurrentProcess();
            foreach (var other in Process.GetProcessesByName(me.ProcessName))
                if (other.Id != me.Id && other.MainWindowHandle != 0) Shell.BringToFront(other.MainWindowHandle);
            Shutdown();
            return;
        }
        DispatcherUnhandledException += (_, error) =>
        {
            var log = Path.Combine(Path.GetTempPath(), "Ferry-error.txt");
            File.WriteAllText(log, error.Exception.ToString());
            MessageBox.Show($"Something went wrong: {error.Exception.Message}\n\nDetails were saved to {log}", "Ferry", MessageBoxButton.OK, MessageBoxImage.Error);
            error.Handled = true;
        };
        Theme.Follow(this);
        new MainWindow().Show();
    }
}
