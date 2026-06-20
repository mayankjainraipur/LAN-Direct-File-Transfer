namespace LanDrop.Protocol;

/// <summary>
/// Shared protocol constants. Both peers must agree on these values for discovery,
/// handshake and transfer to work. Changing any of these breaks compatibility.
/// </summary>
public static class AppProtocol
{
    /// <summary>Identifies our application in every message so foreign packets are ignored.</summary>
    public const string AppId = "LAN-DIRECT-FILE-TRANSFER";

    /// <summary>Protocol/app version exchanged during the handshake.</summary>
    public const string Version = "1.0";

    /// <summary>UDP port used for peer-discovery broadcasts (Layer 2).</summary>
    public const int DiscoveryPort = 50505;

    /// <summary>TCP port used for the handshake (Layer 3) and file transfer (Layer 4).</summary>
    public const int TransferPort = 50506;

    /// <summary>How often a discovery broadcast is sent.</summary>
    public static readonly TimeSpan DiscoveryInterval = TimeSpan.FromSeconds(2);

    /// <summary>A peer is considered lost if nothing is heard from it within this window.</summary>
    public static readonly TimeSpan PeerTimeout = TimeSpan.FromSeconds(6);

    /// <summary>Buffer size for streaming file data (1 MiB) — large buffers keep gigabit links saturated.</summary>
    public const int TransferBufferSize = 1024 * 1024;

    /// <summary>Maximum allowed size of a single JSON control frame (guards against malformed input).</summary>
    public const int MaxControlFrameSize = 8 * 1024 * 1024;
}
