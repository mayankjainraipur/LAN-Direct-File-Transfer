namespace LanDrop.Protocol;

/// <summary>Every control message carries a type that determines which fields are meaningful.</summary>
public enum MessageType
{
    // Discovery (UDP, Layer 2)
    DiscoveryRequest,
    DiscoveryResponse,

    // Handshake / verification (TCP, Layer 3)
    Hello,
    HelloOk,

    // Transfer negotiation + framing (TCP, Layer 4)
    TransferRequest,
    TransferAccept,
    TransferReject,
    FileBegin,
    FileEnd,
    FileAck,
    Done,
    Cancel,
    Error
}

/// <summary>Metadata for one file inside a <see cref="MessageType.TransferRequest"/>.</summary>
public sealed class FileEntry
{
    public string Name { get; set; } = string.Empty;
    public long Size { get; set; }
}

/// <summary>
/// A single control message exchanged over UDP (discovery) or TCP (handshake/transfer).
/// Serialized as length-prefixed JSON. Only the fields relevant to <see cref="Type"/> are populated;
/// the rest stay null/zero and are omitted from the wire payload.
/// </summary>
public sealed class ControlMessage
{
    public MessageType Type { get; set; }

    // Identity / handshake
    public string? AppId { get; set; }
    public string? Version { get; set; }
    public string? InstanceId { get; set; }
    public string? DeviceName { get; set; }
    public int TcpPort { get; set; }

    // Transfer request
    public List<FileEntry>? Files { get; set; }
    public long TotalSize { get; set; }

    // Per-file framing
    public int FileIndex { get; set; }
    public string? FileName { get; set; }
    public long FileSize { get; set; }
    public string? Sha256 { get; set; }

    // Acknowledgements / errors
    public bool Ok { get; set; }
    public string? Reason { get; set; }
}
