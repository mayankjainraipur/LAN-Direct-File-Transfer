using System.IO;
using System.Net.Sockets;
using System.Security.Cryptography;
using LanDrop.Models;
using LanDrop.Protocol;

namespace LanDrop.Services;

/// <summary>Outcome of a send operation.</summary>
public sealed record SendResult(bool Accepted, int FilesCompleted, int FilesTotal, long TotalBytes, TimeSpan Duration, string? Error = null);

/// <summary>
/// Layer 4 (send side) — connects to a peer, performs the handshake, negotiates the transfer,
/// then streams each file while computing its SHA-256. The hash is sent in the trailing
/// <see cref="MessageType.FileEnd"/> frame so the receiver can verify integrity (NFR-02).
/// </summary>
public sealed class TransferClient
{
    private readonly string _deviceName;

    public TransferClient(string deviceName) => _deviceName = deviceName;

    /// <summary>Layer 3 — opens a short-lived connection just to confirm the peer runs our app.</summary>
    public async Task<bool> VerifyAsync(string ip, int port, CancellationToken ct)
    {
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(3));

            using var client = new TcpClient { NoDelay = true };
            await client.ConnectAsync(ip, port, timeout.Token).ConfigureAwait(false);
            using NetworkStream stream = client.GetStream();

            await MessageChannel.WriteAsync(stream, BuildHello(), timeout.Token).ConfigureAwait(false);
            ControlMessage ok = await MessageChannel.ReadAsync(stream, timeout.Token).ConfigureAwait(false);
            return ok.Type == MessageType.HelloOk && ok.AppId == AppProtocol.AppId;
        }
        catch
        {
            return false;
        }
    }

    public async Task<SendResult> SendAsync(PeerInfo peer, IReadOnlyList<TransferItem> items, CancellationToken ct)
    {
        var clock = System.Diagnostics.Stopwatch.StartNew();
        long grandTotal = items.Sum(i => i.Size);
        int port = peer.TcpPort != 0 ? peer.TcpPort : AppProtocol.TransferPort;

        try
        {
            using var client = new TcpClient { NoDelay = true };
            await client.ConnectAsync(peer.IpAddress, port, ct).ConfigureAwait(false);
            using NetworkStream stream = client.GetStream();

            // Handshake.
            await MessageChannel.WriteAsync(stream, BuildHello(), ct).ConfigureAwait(false);
            ControlMessage helloOk = await MessageChannel.ReadAsync(stream, ct).ConfigureAwait(false);
            if (helloOk.Type != MessageType.HelloOk)
                return Fail(items, grandTotal, clock, "Handshake failed");

            // Negotiate the transfer.
            await MessageChannel.WriteAsync(stream, new ControlMessage
            {
                Type = MessageType.TransferRequest,
                TotalSize = grandTotal,
                Files = items.Select(i => new FileEntry { Name = i.FileName, Size = i.Size }).ToList()
            }, ct).ConfigureAwait(false);

            ControlMessage response = await MessageChannel.ReadAsync(stream, ct).ConfigureAwait(false);
            if (response.Type == MessageType.TransferReject)
            {
                foreach (TransferItem it in items) it.Status = TransferStatus.Rejected;
                clock.Stop();
                return new SendResult(false, 0, items.Count, 0, clock.Elapsed, response.Reason ?? "Declined by receiver");
            }
            if (response.Type != MessageType.TransferAccept)
                return Fail(items, grandTotal, clock, "Unexpected response from receiver");

            int completed = 0;
            long bytesSent = 0;

            for (int i = 0; i < items.Count; i++)
            {
                ct.ThrowIfCancellationRequested();
                TransferItem item = items[i];
                item.Status = TransferStatus.Sending;

                await MessageChannel.WriteAsync(stream, new ControlMessage
                {
                    Type = MessageType.FileBegin,
                    FileIndex = i,
                    FileName = item.FileName,
                    FileSize = item.Size
                }, ct).ConfigureAwait(false);

                string hash = await SendFileBodyAsync(stream, item, ct).ConfigureAwait(false);

                await MessageChannel.WriteAsync(stream, new ControlMessage
                {
                    Type = MessageType.FileEnd,
                    FileIndex = i,
                    Sha256 = hash
                }, ct).ConfigureAwait(false);

                ControlMessage ack = await MessageChannel.ReadAsync(stream, ct).ConfigureAwait(false);
                if (ack.Type == MessageType.FileAck && ack.Ok)
                {
                    item.Status = TransferStatus.Completed;
                    completed++;
                    bytesSent += item.Size;
                }
                else
                {
                    item.Status = TransferStatus.Failed;
                    item.ErrorMessage = "Receiver reported a checksum mismatch";
                }
            }

            await MessageChannel.WriteAsync(stream, new ControlMessage { Type = MessageType.Done }, ct).ConfigureAwait(false);
            clock.Stop();
            return new SendResult(true, completed, items.Count, bytesSent, clock.Elapsed);
        }
        catch (OperationCanceledException)
        {
            foreach (TransferItem it in items)
                if (it.Status is TransferStatus.Sending or TransferStatus.Waiting) it.Status = TransferStatus.Cancelled;
            clock.Stop();
            return new SendResult(false, 0, items.Count, 0, clock.Elapsed, "Cancelled");
        }
        catch (Exception ex)
        {
            return Fail(items, grandTotal, clock, ex.Message);
        }
    }

    private static SendResult Fail(IReadOnlyList<TransferItem> items, long total, System.Diagnostics.Stopwatch clock, string error)
    {
        foreach (TransferItem it in items)
            if (it.Status is TransferStatus.Sending or TransferStatus.Waiting)
            {
                it.Status = TransferStatus.Failed;
                it.ErrorMessage = error;
            }
        clock.Stop();
        return new SendResult(false, 0, items.Count, 0, clock.Elapsed, error);
    }

    private static async Task<string> SendFileBodyAsync(NetworkStream stream, TransferItem item, CancellationToken ct)
    {
        using IncrementalHash hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        await using var file = new FileStream(item.SourcePath!, FileMode.Open, FileAccess.Read, FileShare.Read,
            AppProtocol.TransferBufferSize, useAsync: true);

        byte[] buffer = new byte[AppProtocol.TransferBufferSize];
        long sent = 0;
        var sw = System.Diagnostics.Stopwatch.StartNew();
        TimeSpan lastReport = TimeSpan.Zero;
        int read;

        while ((read = await file.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0)
        {
            await stream.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
            hasher.AppendData(buffer, 0, read);
            sent += read;

            TimeSpan elapsed = sw.Elapsed;
            if ((elapsed - lastReport).TotalMilliseconds >= 80 || sent == item.Size)
            {
                double secs = elapsed.TotalSeconds;
                double speed = secs > 0 ? sent / secs : 0;
                item.BytesTransferred = sent;
                item.SpeedBytesPerSecond = speed;
                item.EstimatedTimeRemaining = speed > 1 ? TimeSpan.FromSeconds((item.Size - sent) / speed) : TimeSpan.Zero;
                lastReport = elapsed;
            }
        }

        await stream.FlushAsync(ct).ConfigureAwait(false);
        return Convert.ToHexString(hasher.GetHashAndReset());
    }

    private ControlMessage BuildHello() => new()
    {
        Type = MessageType.Hello,
        AppId = AppProtocol.AppId,
        Version = AppProtocol.Version,
        DeviceName = _deviceName
    };
}
