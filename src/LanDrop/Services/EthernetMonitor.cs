using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;

namespace LanDrop.Services;

/// <summary>A usable IPv4 endpoint on an Ethernet adapter, with its directed broadcast address.</summary>
public sealed record EthernetEndpoint(IPAddress LocalAddress, IPAddress BroadcastAddress);

/// <summary>Snapshot of the current wired-link state.</summary>
public sealed class EthernetStatus
{
    public bool IsConnected { get; init; }
    public IReadOnlyList<EthernetEndpoint> Endpoints { get; init; } = Array.Empty<EthernetEndpoint>();

    /// <summary>The first Ethernet IPv4 address, shown to the user. Null when disconnected.</summary>
    public string? PrimaryLocalIp => Endpoints.Count > 0 ? Endpoints[0].LocalAddress.ToString() : null;
}

/// <summary>
/// Layer 1 — watches Ethernet adapters and reports whether a usable wired link exists,
/// plus the local IPv4 address(es) and their broadcast addresses used by discovery.
/// This monitor is strictly read-only: it never changes any adapter configuration (NIR-01/02).
/// </summary>
public sealed class EthernetMonitor : IDisposable
{
    private readonly System.Timers.Timer _pollTimer;
    private EthernetStatus _status = new();
    private bool _disposed;

    /// <summary>Raised on the timer/event thread whenever the connection state meaningfully changes.</summary>
    public event EventHandler<EthernetStatus>? StatusChanged;

    public EthernetStatus Status => _status;

    public EthernetMonitor()
    {
        // Adapter link events aren't always reliable, so we also poll as a safety net.
        _pollTimer = new System.Timers.Timer(2000) { AutoReset = true };
        _pollTimer.Elapsed += (_, _) => Refresh();
    }

    public void Start()
    {
        NetworkChange.NetworkAddressChanged += OnNetworkChanged;
        NetworkChange.NetworkAvailabilityChanged += OnNetworkChanged;
        _pollTimer.Start();
        Refresh();
    }

    private void OnNetworkChanged(object? sender, EventArgs e) => Refresh();

    public void Refresh()
    {
        var endpoints = new List<EthernetEndpoint>();

        foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (nic.NetworkInterfaceType != NetworkInterfaceType.Ethernet) continue;
            if (nic.OperationalStatus != OperationalStatus.Up) continue;

            foreach (var ua in nic.GetIPProperties().UnicastAddresses)
            {
                if (ua.Address.AddressFamily != AddressFamily.InterNetwork) continue; // IPv4 only
                IPAddress? mask = ua.IPv4Mask;
                if (mask is null || mask.Equals(IPAddress.Any)) continue;

                endpoints.Add(new EthernetEndpoint(ua.Address, ComputeBroadcast(ua.Address, mask)));
            }
        }

        var newStatus = new EthernetStatus { IsConnected = endpoints.Count > 0, Endpoints = endpoints };

        bool changed = newStatus.IsConnected != _status.IsConnected
                       || newStatus.PrimaryLocalIp != _status.PrimaryLocalIp
                       || newStatus.Endpoints.Count != _status.Endpoints.Count;

        _status = newStatus;
        if (changed) StatusChanged?.Invoke(this, newStatus);
    }

    private static IPAddress ComputeBroadcast(IPAddress address, IPAddress mask)
    {
        byte[] a = address.GetAddressBytes();
        byte[] m = mask.GetAddressBytes();
        byte[] b = new byte[4];
        for (int i = 0; i < 4; i++) b[i] = (byte)(a[i] | (~m[i] & 0xFF));
        return new IPAddress(b);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        NetworkChange.NetworkAddressChanged -= OnNetworkChanged;
        NetworkChange.NetworkAvailabilityChanged -= OnNetworkChanged;
        _pollTimer.Stop();
        _pollTimer.Dispose();
    }
}
