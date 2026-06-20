using System.Windows;
using System.Windows.Media;
using LanDrop.ViewModels;

namespace LanDrop;

/// <summary>
/// Interaction logic for MainWindow.xaml. Owns the <see cref="MainViewModel"/> lifecycle and
/// translates the drag-and-drop surface into send operations (FR-07).
/// </summary>
public partial class MainWindow : Window
{
    private static readonly Brush IdleBorder = new SolidColorBrush(Color.FromRgb(0xB7, 0xC2, 0xCF));
    private static readonly Brush ActiveBorder = new SolidColorBrush(Color.FromRgb(0x1B, 0x6E, 0xC2));
    private static readonly Brush ActiveFill = new SolidColorBrush(Color.FromRgb(0xEF, 0xF5, 0xFC));

    private readonly MainViewModel _viewModel;

    public MainWindow()
    {
        InitializeComponent();
        _viewModel = new MainViewModel();
        DataContext = _viewModel;
        Loaded += (_, _) => _viewModel.Start();
        Closing += (_, _) => _viewModel.Dispose();
    }

    private bool HasFiles(DragEventArgs e) => e.Data.GetDataPresent(DataFormats.FileDrop);

    private void OnDragEnter(object sender, DragEventArgs e) => OnDragOver(sender, e);

    private void OnDragOver(object sender, DragEventArgs e)
    {
        bool allowed = HasFiles(e) && _viewModel.ReadyToTransfer;
        e.Effects = allowed ? DragDropEffects.Copy : DragDropEffects.None;
        if (allowed)
        {
            DropZone.BorderBrush = ActiveBorder;
            DropZone.Background = ActiveFill;
        }
        e.Handled = true;
    }

    private void OnDragLeave(object sender, DragEventArgs e) => ResetDropZone();

    private async void OnDrop(object sender, DragEventArgs e)
    {
        ResetDropZone();
        if (!HasFiles(e)) return;

        if (e.Data.GetData(DataFormats.FileDrop) is string[] paths && paths.Length > 0)
            await _viewModel.SendPathsAsync(paths);
    }

    private void ResetDropZone()
    {
        DropZone.BorderBrush = IdleBorder;
        DropZone.Background = Brushes.White;
    }
}
