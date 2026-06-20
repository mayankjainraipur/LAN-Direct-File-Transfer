using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using LanDrop.Models;
using LanDrop.Protocol;

namespace LanDrop.Services;

/// <summary>Details of an incoming transfer offer, handed to the UI for an accept/reject decision.</summary>
public sealed class IncomingTransferRequest
{
    public required string PeerName { get; init; }
    public required string PeerIp { get; init; }
    public required IReadOnlyList<FileEntry> Files { get; init; }
    public long TotalSize { get; init; }
}

/// <summary>The UI's answer to an <see cref="IncomingTransferRequest"/>.</summary>
public sealed class ReceiveDecision
{
    public bool Accept { get; init; }
    public string? Folder { get; init; }

    /// <summary>Queue items (one per file, in order) the server updates as bytes arrive.</summary>
    public IReadOnlyList<TransferItem>? Items { get; init; }

    public static ReceiveDecision Reject() => new() { Accept = false };

    public static ReceiveDecision AcceptInto(string folder, IReadOnlyList<TransferItem> items)
        => new() { Accept = true, Folder = folder, Items = items };
}

/// <summary>Summary reported when an incoming transfer finishes.</summary>
public sealed record ReceiveSummary(int FilesCompleted, int FilesTotal, long TotalBytes, TimeSpan Duration);

/// <summary>
/// Layers 3 + 4 (receive side) — a TCP listener that answers the handshake and receives files.
/// Each file is written to a <c>.lan-part</c> temp file while its SHA-256 is computed; the temp
/// file is only promoted to its final name if the checksum matches (NFR-02). Partial files are
/// deleted on failure (NIR-06).
/// </summary>
public sealed class TransferServer : IDisposable
{
    private readonly string _deviceName;
    private TcpListener? _listener;
    private CancellationTokenSource? _cts;
    private Task? _acceptTask;

    /// <summary>Invoked when a peer asks to send files. Returns the accept/reject decision.</summary>
    public Func<IncomingTransferRequest, Task<ReceiveDecision>>? OnTransferRequested { get; set; }

    public event Action<string>? TransferFailed;
    public event Action<ReceiveSummary>? TransferCompleted;

    public TransferServer(string deviceName) => _deviceName = deviceName;

    public void Start()
    {
        _cts = new CancellationTokenSource();
        _listener = new TcpListener(IPAddress.Any, AppProtocol.TransferPort);
        _listener.Start();
        _acceptTask = Task.Run(() => AcceptLoopAsync(_cts.Token));
    }

    private async Task AcceptLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            TcpClient client;
            try
            {
                client = await _listener!.AcceptTcpClientAsync(ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) { break; }
            catch (ObjectDisposedException) { break; }
            catch (SocketException) { break; }

            _ = Task.Run(() => HandleClientAsync(client, ct), ct);
        }
    }

    private async Task HandleClientAsync(TcpClient client, CancellationToken ct)
    {
        using (client)
        {
            client.NoDelay = true;
            using NetworkStream stream = client.GetStream();
            string peerIp = (client.Client.RemoteEndPoint as IPEndPoint)?.Address.ToString() ?? "unknown";

            try
            {
                ControlMessage hello = await MessageChannel.ReadAsync(stream, ct).ConfigureAwait(false);
                if (hello.Type != MessageType.Hello || hello.AppId != AppProtocol.AppId)
                {
                    await MessageChannel.WriteAsync(stream,
                        new ControlMessage { Type = MessageType.Error, Reason = "Unrecognized client" }, ct).ConfigureAwait(false);
                    return;
                }

                // Layer 3 — answer the handshake so the peer knows we are compatible.
                await MessageChannel.WriteAsync(stream, new ControlMessage
                {
                    Type = MessageType.HelloOk,
                    AppId = AppProtocol.AppId,
                    Version = AppProtocol.Version,
                    DeviceName = _deviceName
                }, ct).ConfigureAwait(false);

                // The next frame tells us whether this was just a verification probe or a real transfer.
                ControlMessage next;
                try { next = await MessageChannel.ReadAsync(stream, ct).ConfigureAwait(false); }
                catch (EndOfStreamException) { return; } // verification probe closed the connection

                if (next.Type != MessageType.TransferRequest) return;

                await ReceiveTransferAsync(stream, next, peerIp, hello.DeviceName ?? "Unknown", ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) { }
            catch (Exception ex)
            {
                TransferFailed?.Invoke(ex.Message);
            }
        }
    }

    private async Task ReceiveTransferAsync(NetworkStream stream, ControlMessage request, string peerIp, string peerName, CancellationToken ct)
    {
        IReadOnlyList<FileEntry> files = request.Files ?? new List<FileEntry>();
        var info = new IncomingTransferRequest
        {
            PeerName = peerName,
            PeerIp = peerIp,
            Files = files,
            TotalSize = request.TotalSize
        };

        ReceiveDecision decision = OnTransferRequested is null
            ? ReceiveDecision.Reject()
            : await OnTransferRequested(info).ConfigureAwait(false);

        if (!decision.Accept || decision.Folder is null || decision.Items is null)
        {
            await MessageChannel.WriteAsync(stream,
                new ControlMessage { Type = MessageType.TransferReject, Reason = "Declined by user" }, ct).ConfigureAwait(false);
            return;
        }

        Directory.CreateDirectory(decision.Folder);
        await MessageChannel.WriteAsync(stream, new ControlMessage { Type = MessageType.TransferAccept }, ct).ConfigureAwait(false);

        IReadOnlyList<TransferItem> items = decision.Items;
        var tempPaths = new List<string>();
        int completed = 0;
        long totalBytes = 0;
        var clock = System.Diagnostics.Stopwatch.StartNew();

        try
        {
            for (int i = 0; i < files.Count; i++)
            {
                ControlMessage begin = await MessageChannel.ReadAsync(stream, ct).ConfigureAwait(false);
                if (begin.Type != MessageType.FileBegin) throw new InvalidDataException("Expected FileBegin frame.");

                TransferItem item = items[i];
                item.Status = TransferStatus.Receiving;

                string safeName = SanitizeFileName(begin.FileName ?? $"file_{i}");
                string finalPath = MakeUniquePath(Path.Combine(decision.Folder, safeName));
                string tempPath = finalPath + ".lan-part";
                tempPaths.Add(tempPath);
                item.DestinationPath = finalPath;

                string actualHash = await ReceiveFileBodyAsync(stream, tempPath, begin.FileSize, item, ct).ConfigureAwait(false);

                ControlMessage end = await MessageChannel.ReadAsync(stream, ct).ConfigureAwait(false);
                if (end.Type != MessageType.FileEnd) throw new InvalidDataException("Expected FileEnd frame.");

                bool ok = string.Equals(actualHash, end.Sha256, StringComparison.OrdinalIgnoreCase);
                if (ok)
                {
                    File.Move(tempPath, finalPath, overwrite: false);
                    item.BytesTransferred = begin.FileSize;
                    item.Status = TransferStatus.Completed;
                    completed++;
                    totalBytes += begin.FileSize;
                }
                else
                {
                    SafeDelete(tempPath);
                    item.Status = TransferStatus.Failed;
                    item.ErrorMessage = "Checksum mismatch";
                }

                await MessageChannel.WriteAsync(stream,
                    new ControlMessage { Type = MessageType.FileAck, FileIndex = i, Ok = ok }, ct).ConfigureAwait(false);
            }

            // Drain the sender's final Done frame (best effort).
            try { await MessageChannel.ReadAsync(stream, ct).ConfigureAwait(false); } catch (EndOfStreamException) { }

            clock.Stop();
            TransferCompleted?.Invoke(new ReceiveSummary(completed, files.Count, totalBytes, clock.Elapsed));
        }
        catch
        {
            foreach (string t in tempPaths) SafeDelete(t);
            foreach (TransferItem it in items)
                if (it.Status == TransferStatus.Receiving) it.Status = TransferStatus.Failed;
            throw;
        }
    }

    private static async Task<string> ReceiveFileBodyAsync(NetworkStream stream, string tempPath, long size, TransferItem item, CancellationToken ct)
    {
        using IncrementalHash hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        await using var file = new FileStream(tempPath, FileMode.Create, FileAccess.Write, FileShare.None,
            AppProtocol.TransferBufferSize, useAsync: true);

        byte[] buffer = new byte[AppProtocol.TransferBufferSize];
        long remaining = size;
        long received = 0;
        var sw = System.Diagnostics.Stopwatch.StartNew();
        TimeSpan lastReport = TimeSpan.Zero;

        while (remaining > 0)
        {
            int toRead = (int)Math.Min(buffer.Length, remaining);
            int read = await stream.ReadAsync(buffer.AsMemory(0, toRead), ct).ConfigureAwait(false);
            if (read == 0) throw new EndOfStreamException("Connection closed during file transfer.");

            await file.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
            hasher.AppendData(buffer, 0, read);
            remaining -= read;
            received += read;

            TimeSpan elapsed = sw.Elapsed;
            if ((elapsed - lastReport).TotalMilliseconds >= 80 || remaining == 0)
            {
                UpdateProgress(item, received, size, elapsed);
                lastReport = elapsed;
            }
        }

        await file.FlushAsync(ct).ConfigureAwait(false);
        return Convert.ToHexString(hasher.GetHashAndReset());
    }

    private static void UpdateProgress(TransferItem item, long done, long total, TimeSpan elapsed)
    {
        double secs = elapsed.TotalSeconds;
        double speed = secs > 0 ? done / secs : 0;
        item.BytesTransferred = done;
        item.SpeedBytesPerSecond = speed;
        item.EstimatedTimeRemaining = speed > 1 ? TimeSpan.FromSeconds((total - done) / speed) : TimeSpan.Zero;
    }

    private static string SanitizeFileName(string name)
    {
        name = Path.GetFileName(name); // strip any directory components the sender included
        foreach (char c in Path.GetInvalidFileNameChars()) name = name.Replace(c, '_');
        return string.IsNullOrWhiteSpace(name) ? "received_file" : name;
    }

    private static string MakeUniquePath(string path)
    {
        if (!File.Exists(path)) return path;
        string dir = Path.GetDirectoryName(path)!;
        string name = Path.GetFileNameWithoutExtension(path);
        string ext = Path.GetExtension(path);
        for (int i = 1; ; i++)
        {
            string candidate = Path.Combine(dir, $"{name} ({i}){ext}");
            if (!File.Exists(candidate)) return candidate;
        }
    }

    private static void SafeDelete(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); } catch { }
    }

    public void Dispose()
    {
        try { _cts?.Cancel(); } catch { }
        try { _listener?.Stop(); } catch { }
        try { _acceptTask?.Wait(TimeSpan.FromSeconds(2)); } catch { }
        _cts?.Dispose();
    }
}
