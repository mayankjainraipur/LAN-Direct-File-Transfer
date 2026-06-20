using System.Windows;
using System.Windows.Threading;

namespace LanDrop;

/// <summary>
/// Interaction logic for App.xaml. Guarantees the view model (and therefore every socket,
/// listener and background task) is disposed on normal exit, on process exit and on a crash,
/// so nothing is left running after the app closes (NIR-06).
/// </summary>
public partial class App : Application
{
    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        DispatcherUnhandledException += OnUnhandledException;
        AppDomain.CurrentDomain.ProcessExit += (_, _) => DisposeViewModel();
    }

    private void OnUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        DisposeViewModel();
        MessageBox.Show(
            $"An unexpected error occurred and the app will close:\n\n{e.Exception.Message}",
            "LAN Direct File Transfer", MessageBoxButton.OK, MessageBoxImage.Error);
        e.Handled = true;
        Shutdown();
    }

    private void DisposeViewModel()
    {
        if (MainWindow?.DataContext is IDisposable disposable)
            disposable.Dispose();
    }
}
