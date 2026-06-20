using CommunityToolkit.Mvvm.ComponentModel;

namespace LanDrop.Models;

/// <summary>
/// One file in the transfer queue. The progress-related fields are updated live by the
/// transfer engine; WPF data binding marshals those updates to the UI thread automatically.
/// </summary>
public partial class TransferItem : ObservableObject
{
    public required string FileName { get; init; }
    public required long Size { get; init; }
    public required TransferDirection Direction { get; init; }

    /// <summary>Absolute source path (for sends). Null for received files.</summary>
    public string? SourcePath { get; init; }

    /// <summary>Absolute destination path (for receives). Set once the file starts arriving.</summary>
    [ObservableProperty] private string? _destinationPath;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ProgressPercent))]
    private long _bytesTransferred;

    [ObservableProperty] private double _speedBytesPerSecond;
    [ObservableProperty] private TimeSpan _estimatedTimeRemaining;
    [ObservableProperty] private TransferStatus _status = TransferStatus.Waiting;
    [ObservableProperty] private string? _errorMessage;

    /// <summary>Completion percentage 0–100. Empty files report 100.</summary>
    public double ProgressPercent => Size <= 0 ? 100.0 : Math.Min(100.0, BytesTransferred * 100.0 / Size);
}
