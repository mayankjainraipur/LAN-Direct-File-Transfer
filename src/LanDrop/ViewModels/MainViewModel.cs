using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using LanDrop.Models;
using LanDrop.Services;
using LanDrop.Ui;

namespace LanDrop.ViewModels;

/// <summary>
/// Coordinates the four service layers and exposes everything the dashboard binds to.
/// All service callbacks arrive on background threads and are marshalled to the UI thread
/// via the captured <see cref="Dispatcher"/>.
/// </summary>
public sealed partial class MainViewModel : ObservableObject, IDisposable
{
    private readonly Dispatcher _dispatcher;
    private readonly EthernetMonitor _ethernet;
    private readonly DiscoveryService _discovery;
    private readonly TransferServer _server;
    private readonly TransferClient _client;

    private readonly CancellationTokenSource _lifetimeCts = new();
    private readonly SemaphoreSlim _sendGate = new(1, 1);
    private readonly HashSet<string> _verifying = new();
    private CancellationTokenSource? _transferCts;
    private bool _disposed;

    public string LocalDeviceName { get; }

    [ObservableProperty] private string _localIp = "—";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(EthernetStatusText))]
    private bool _ethernetConnected;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(PeerStatusText))]
    [NotifyPropertyChangedFor(nameof(HasPeer))]
    private PeerInfo? _activePeer;

    [ObservableProperty] private string _receiveFolder;
    [ObservableProperty] private string _statusMessage = "Starting…";
    [ObservableProperty] private bool _isTransferring;

    public ObservableCollection<TransferItem> TransferQueue { get; } = new();

    public string EthernetStatusText => EthernetConnected ? "Connected" : "Disconnected";
    public string PeerStatusText => ActivePeer is not null ? "Found" : "Waiting…";
    public bool HasPeer => ActivePeer is not null;
    public bool ReadyToTransfer => EthernetConnected && ActivePeer is { IsVerified: true };
    public string ReadyText => ReadyToTransfer ? "Yes" : "No";

    public MainViewModel()
    {
        _dispatcher = Dispatcher.CurrentDispatcher;
        LocalDeviceName = Environment.MachineName;
        _receiveFolder = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            "Downloads", "LAN Direct File Transfer");

        string instanceId = Guid.NewGuid().ToString("N");

        _ethernet = new EthernetMonitor();
        _discovery = new DiscoveryService(instanceId, LocalDeviceName, () => _ethernet.Status);
        _server = new TransferServer(LocalDeviceName);
        _client = new TransferClient(LocalDeviceName);

        _ethernet.StatusChanged += (_, status) => _dispatcher.InvokeAsync(() => OnEthernetChanged(status));
        _discovery.PeerDiscovered += p => _dispatcher.InvokeAsync(() => OnPeerSeen(p));
        _discovery.PeerUpdated += p => _dispatcher.InvokeAsync(() => OnPeerSeen(p));
        _discovery.PeerLost += p => _dispatcher.InvokeAsync(() => OnPeerLost(p));
        _server.OnTransferRequested = HandleIncomingAsync;
        _server.TransferCompleted += s => _dispatcher.InvokeAsync(() => OnReceiveCompleted(s));
        _server.TransferFailed += msg => _dispatcher.InvokeAsync(() => StatusMessage = $"Receive failed: {msg}");
    }

    public void Start()
    {
        _ethernet.Start();
        _discovery.Start();
        _server.Start();
        OnEthernetChanged(_ethernet.Status);
        StatusMessage = "Waiting for a device on the other end of the cable…";
    }

    // ---- Connection / discovery handling (UI thread) ----

    private void OnEthernetChanged(EthernetStatus status)
    {
        EthernetConnected = status.IsConnected;
        LocalIp = status.PrimaryLocalIp ?? "—";
        if (!status.IsConnected)
        {
            ActivePeer = null;
            StatusMessage = "Ethernet disconnected. Plug in the LAN cable.";
        }
        RaiseReadyChanged();
    }

    private void OnPeerSeen(PeerInfo peer)
    {
        ActivePeer ??= peer;

        if (!peer.IsVerified) StartVerification(peer);

        if (ActivePeer == peer && !peer.IsVerified)
            StatusMessage = $"Found {peer.DeviceName} — verifying…";
    }

    private void OnPeerLost(PeerInfo peer)
    {
        if (ActivePeer == peer)
        {
            ActivePeer = null;
            StatusMessage = "Peer disconnected. Waiting for a device…";
            RaiseReadyChanged();
        }
    }

    private void StartVerification(PeerInfo peer)
    {
        lock (_verifying)
        {
            if (!_verifying.Add(peer.InstanceId)) return; // already verifying
        }

        string ip = peer.IpAddress;
        int port = peer.TcpPort;
        _ = Task.Run(async () =>
        {
            bool ok = await _client.VerifyAsync(ip, port, _lifetimeCts.Token).ConfigureAwait(false);
            await _dispatcher.InvokeAsync(() =>
            {
                lock (_verifying) { _verifying.Remove(peer.InstanceId); }
                peer.IsVerified = ok;
                if (ok && ActivePeer == peer)
                {
                    StatusMessage = $"Ready to transfer with {peer.DeviceName}.";
                    RaiseReadyChanged();
                }
            });
        });
    }

    private void RaiseReadyChanged()
    {
        OnPropertyChanged(nameof(ReadyToTransfer));
        OnPropertyChanged(nameof(ReadyText));
        SelectFilesCommand.NotifyCanExecuteChanged();
    }

    // ---- Receiving ----

    private async Task<ReceiveDecision> HandleIncomingAsync(IncomingTransferRequest request)
    {
        return await _dispatcher.InvokeAsync(() =>
        {
            string sizeText = ByteFormatter.Format(request.TotalSize);
            string prompt =
                $"{request.PeerName} ({request.PeerIp}) wants to send you " +
                $"{request.Files.Count} file(s) totalling {sizeText}.\n\n" +
                $"They will be saved to:\n{ReceiveFolder}\n\nAccept this transfer?";

            MessageBoxResult answer = Application.Current?.MainWindow is { } owner
                ? MessageBox.Show(owner, prompt, "Incoming Transfer", MessageBoxButton.YesNo, MessageBoxImage.Question)
                : MessageBox.Show(prompt, "Incoming Transfer", MessageBoxButton.YesNo, MessageBoxImage.Question);

            if (answer != MessageBoxResult.Yes)
            {
                StatusMessage = $"Declined transfer from {request.PeerName}.";
                return ReceiveDecision.Reject();
            }

            var items = request.Files
                .Select(f => new TransferItem
                {
                    FileName = f.Name,
                    Size = f.Size,
                    Direction = TransferDirection.Receive,
                    Status = TransferStatus.Waiting
                })
                .ToList();

            foreach (TransferItem it in items) TransferQueue.Add(it);
            StatusMessage = $"Receiving {items.Count} file(s) from {request.PeerName}…";
            return ReceiveDecision.AcceptInto(ReceiveFolder, items);
        }).Task.ConfigureAwait(false);
    }

    private void OnReceiveCompleted(ReceiveSummary s)
    {
        double avg = s.Duration.TotalSeconds > 0 ? s.TotalBytes / s.Duration.TotalSeconds : 0;
        StatusMessage =
            $"Received {s.FilesCompleted}/{s.FilesTotal} file(s) · {ByteFormatter.Format(s.TotalBytes)} · " +
            $"avg {ByteFormatter.Format(avg)}/s · {s.Duration.TotalSeconds:0.0}s. Saved to {ReceiveFolder}.";
    }

    // ---- Sending ----

    public async Task SendPathsAsync(IEnumerable<string> paths)
    {
        if (!ReadyToTransfer || ActivePeer is null)
        {
            StatusMessage = "No verified device is ready to receive yet.";
            return;
        }

        // v1 sends individual files; folders are skipped (with a note).
        var files = new List<string>();
        int skippedFolders = 0;
        foreach (string p in paths)
        {
            if (Directory.Exists(p)) skippedFolders++;
            else if (File.Exists(p)) files.Add(p);
        }

        if (files.Count == 0)
        {
            StatusMessage = skippedFolders > 0
                ? "Folders aren't supported in v1 — please drop individual files."
                : "No files to send.";
            return;
        }

        var items = files.Select(p =>
        {
            var fi = new FileInfo(p);
            return new TransferItem
            {
                FileName = fi.Name,
                Size = fi.Length,
                SourcePath = fi.FullName,
                Direction = TransferDirection.Send,
                Status = TransferStatus.Waiting
            };
        }).ToList();

        foreach (TransferItem it in items) TransferQueue.Add(it);

        PeerInfo peer = ActivePeer;
        await _sendGate.WaitAsync(_lifetimeCts.Token).ConfigureAwait(true);
        try
        {
            _transferCts = CancellationTokenSource.CreateLinkedTokenSource(_lifetimeCts.Token);
            IsTransferring = true;
            CancelCommand.NotifyCanExecuteChanged();

            string noun = skippedFolders > 0 ? $" ({skippedFolders} folder(s) skipped)" : "";
            StatusMessage = $"Sending {items.Count} file(s) to {peer.DeviceName}…{noun}";

            CancellationToken ct = _transferCts.Token;
            SendResult result = await Task.Run(() => _client.SendAsync(peer, items, ct)).ConfigureAwait(true);
            ShowSendSummary(result, peer);
        }
        finally
        {
            IsTransferring = false;
            CancelCommand.NotifyCanExecuteChanged();
            _transferCts?.Dispose();
            _transferCts = null;
            _sendGate.Release();
        }
    }

    private void ShowSendSummary(SendResult result, PeerInfo peer)
    {
        if (!result.Accepted && result.Error == "Declined by receiver")
            StatusMessage = $"{peer.DeviceName} declined the transfer.";
        else if (result.Error == "Cancelled")
            StatusMessage = "Transfer cancelled.";
        else if (result.Error is not null && result.FilesCompleted == 0)
            StatusMessage = $"Transfer failed: {result.Error}";
        else
        {
            double avg = result.Duration.TotalSeconds > 0 ? result.TotalBytes / result.Duration.TotalSeconds : 0;
            StatusMessage =
                $"Sent {result.FilesCompleted}/{result.FilesTotal} file(s) · {ByteFormatter.Format(result.TotalBytes)} · " +
                $"avg {ByteFormatter.Format(avg)}/s · {result.Duration.TotalSeconds:0.0}s.";
        }
    }

    // ---- Commands ----

    private bool CanSend() => ReadyToTransfer;

    [RelayCommand(CanExecute = nameof(CanSend))]
    private async Task SelectFiles()
    {
        var dialog = new Microsoft.Win32.OpenFileDialog
        {
            Title = "Select files to send",
            Multiselect = true,
            CheckFileExists = true
        };
        if (dialog.ShowDialog() == true)
            await SendPathsAsync(dialog.FileNames);
    }

    [RelayCommand]
    private void ChangeReceiveFolder()
    {
        var dialog = new Microsoft.Win32.OpenFolderDialog
        {
            Title = "Choose where received files are saved",
            InitialDirectory = Directory.Exists(ReceiveFolder) ? ReceiveFolder : null
        };
        if (dialog.ShowDialog() == true)
            ReceiveFolder = dialog.FolderName;
    }

    [RelayCommand]
    private void OpenReceiveFolder()
    {
        try
        {
            Directory.CreateDirectory(ReceiveFolder);
            Process.Start(new ProcessStartInfo("explorer.exe", $"\"{ReceiveFolder}\"") { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            StatusMessage = $"Couldn't open folder: {ex.Message}";
        }
    }

    [RelayCommand]
    private void ClearCompleted()
    {
        for (int i = TransferQueue.Count - 1; i >= 0; i--)
        {
            if (TransferQueue[i].Status is TransferStatus.Completed or TransferStatus.Failed
                or TransferStatus.Rejected or TransferStatus.Cancelled)
            {
                TransferQueue.RemoveAt(i);
            }
        }
    }

    private bool CanCancel() => IsTransferring;

    [RelayCommand(CanExecute = nameof(CanCancel))]
    private void Cancel()
    {
        _transferCts?.Cancel();
        StatusMessage = "Cancelling…";
    }

    [RelayCommand]
    private async Task RetryFailed()
    {
        var failedPaths = TransferQueue
            .Where(t => t.Direction == TransferDirection.Send && t.Status == TransferStatus.Failed && t.SourcePath is not null)
            .Select(t => t.SourcePath!)
            .Distinct()
            .ToList();

        if (failedPaths.Count == 0)
        {
            StatusMessage = "Nothing to retry.";
            return;
        }

        // Remove the old failed rows so the retry shows fresh progress.
        for (int i = TransferQueue.Count - 1; i >= 0; i--)
        {
            TransferItem it = TransferQueue[i];
            if (it.Direction == TransferDirection.Send && it.Status == TransferStatus.Failed && it.SourcePath is not null)
                TransferQueue.RemoveAt(i);
        }

        await SendPathsAsync(failedPaths);
    }

    // ---- Cleanup (NIR-06) ----

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        try { _lifetimeCts.Cancel(); } catch { }
        try { _transferCts?.Cancel(); } catch { }

        _discovery.Dispose();
        _server.Dispose();
        _ethernet.Dispose();

        _lifetimeCts.Dispose();
        _sendGate.Dispose();
    }
}
