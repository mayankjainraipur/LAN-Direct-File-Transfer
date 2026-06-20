using CommunityToolkit.Mvvm.ComponentModel;

namespace LanDrop.Models;

/// <summary>A peer discovered on the LAN that is running the same application.</summary>
public partial class PeerInfo : ObservableObject
{
    /// <summary>Random per-run identifier used to tell peers apart and ignore our own packets.</summary>
    public required string InstanceId { get; init; }

    [ObservableProperty] private string _deviceName = "Unknown";
    [ObservableProperty] private string _ipAddress = "";
    [ObservableProperty] private int _tcpPort;
    [ObservableProperty] private bool _isVerified;
    [ObservableProperty] private DateTime _lastSeenUtc;
}
