namespace LanDrop.Models;

public enum TransferDirection
{
    Send,
    Receive
}

public enum TransferStatus
{
    Waiting,
    Sending,
    Receiving,
    Completed,
    Failed,
    Rejected,
    Cancelled
}
