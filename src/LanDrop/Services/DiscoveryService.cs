using System.Net;
using System.Net.Sockets;
using LanDrop.Models;
using LanDrop.Protocol;

namespace LanDrop.Services;

/// <summary>
/// Layer 2 — discovers another instance of the app via UDP broadcast.
/// Each instance broadcasts a <see cref="MessageType.DiscoveryRequest"/> on every Ethernet
/// subnet's broadcast address, answers requests from others with a
/// <see cref="MessageType.DiscoveryResponse"/>, and tracks peers it hears from. A random
/// <c>instanceId</c> in every packet lets an instance ignore its own broadcasts.
/// </summary>
public sealed class DiscoveryService : IDisposable
{
    private readonly string _instanceId;
    private readonly string _deviceName;
    private readonly Func<EthernetStatus> _getEthernet;

    private readonly Dictionary<string, PeerInfo> _peers = new();
    private readonly object _gate = new();

    private UdpClient? _udp;
    private CancellationTokenSource? _cts;
    private Task? _listenTask;
    private Task? _broadcastTask;
    private Task? _sweepTask;

    public event Action<PeerInfo>? PeerDiscovered;
    public event Action<PeerInfo>? PeerUpdated;
    public event Action<PeerInfo>? PeerLost;

    public DiscoveryService(string instanceId, string deviceName, Func<EthernetStatus> getEthernet)
    {
        _instanceId = instanceId;
        _deviceName = deviceName;
        _getEthernet = getEthernet;
    }

    public void Start()
    {
        _cts = new CancellationTokenSource();

        _udp = new UdpClient(AddressFamily.InterNetwork);
        _udp.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
        _udp.EnableBroadcast = true;
        _udp.Client.Bind(new IPEndPoint(IPAddress.Any, AppProtocol.DiscoveryPort));

        var ct = _cts.Token;
        _listenTask = Task.Run(() => ListenLoopAsync(ct), ct);
        _broadcastTask = Task.Run(() => BroadcastLoopAsync(ct), ct);
        _sweepTask = Task.Run(() => SweepLoopAsync(ct), ct);
    }

    private async Task ListenLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            UdpReceiveResult result;
            try
            {
                result = await _udp!.ReceiveAsync(ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) { break; }
            catch (ObjectDisposedException) { break; }
            catch (SocketException) { continue; }

            ControlMessage? msg = null;
            try { msg = MessageChannel.Deserialize(result.Buffer); }
            catch { /* ignore malformed packets */ }
            if (msg is null) continue;
            if (msg.InstanceId == _instanceId) continue;             // our own broadcast
            if (msg.AppId is not null && msg.AppId != AppProtocol.AppId) continue;

            switch (msg.Type)
            {
                case MessageType.DiscoveryRequest:
                    HandlePeerSeen(msg, result.RemoteEndPoint);
                    await SendIdentityAsync(MessageType.DiscoveryResponse, result.RemoteEndPoint, ct).ConfigureAwait(false);
                    break;
                case MessageType.DiscoveryResponse:
                    HandlePeerSeen(msg, result.RemoteEndPoint);
                    break;
            }
        }
    }

    private void HandlePeerSeen(ControlMessage msg, IPEndPoint remote)
    {
        if (msg.InstanceId is null) return;

        bool isNew;
        PeerInfo peer;
        lock (_gate)
        {
            if (!_peers.TryGetValue(msg.InstanceId, out peer!))
            {
                peer = new PeerInfo { InstanceId = msg.InstanceId };
                _peers[msg.InstanceId] = peer;
                isNew = true;
            }
            else
            {
                isNew = false;
            }

            peer.DeviceName = msg.DeviceName ?? "Unknown";
            peer.IpAddress = remote.Address.ToString();
            peer.TcpPort = msg.TcpPort != 0 ? msg.TcpPort : AppProtocol.TransferPort;
            peer.LastSeenUtc = DateTime.UtcNow;
        }

        if (isNew) PeerDiscovered?.Invoke(peer);
        else PeerUpdated?.Invoke(peer);
    }

    private async Task BroadcastLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            byte[] data = MessageChannel.Serialize(BuildIdentity(MessageType.DiscoveryRequest));
            var endpoints = _getEthernet().Endpoints;

            // Directed broadcast per Ethernet subnet routes out the correct adapter (e.g. 169.254.255.255).
            foreach (var ep in endpoints)
            {
                await TrySendAsync(data, new IPEndPoint(ep.BroadcastAddress, AppProtocol.DiscoveryPort), ct).ConfigureAwait(false);
            }

            // Limited broadcast as a fallback (covers the common single-adapter direct-cable case).
            await TrySendAsync(data, new IPEndPoint(IPAddress.Broadcast, AppProtocol.DiscoveryPort), ct).ConfigureAwait(false);

            try { await Task.Delay(AppProtocol.DiscoveryInterval, ct).ConfigureAwait(false); }
            catch (OperationCanceledException) { break; }
        }
    }

    private async Task SweepLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try { await Task.Delay(1000, ct).ConfigureAwait(false); }
            catch (OperationCanceledException) { break; }

            List<PeerInfo> lost = new();
            lock (_gate)
            {
                DateTime now = DateTime.UtcNow;
                foreach (var kvp in _peers.ToList())
                {
                    if (now - kvp.Value.LastSeenUtc > AppProtocol.PeerTimeout)
                    {
                        lost.Add(kvp.Value);
                        _peers.Remove(kvp.Key);
                    }
                }
            }
            foreach (var p in lost) PeerLost?.Invoke(p);
        }
    }

    private async Task SendIdentityAsync(MessageType type, IPEndPoint target, CancellationToken ct)
        => await TrySendAsync(MessageChannel.Serialize(BuildIdentity(type)), target, ct).ConfigureAwait(false);

    private async Task TrySendAsync(byte[] data, IPEndPoint target, CancellationToken ct)
    {
        try { await _udp!.SendAsync(data, target, ct).ConfigureAwait(false); }
        catch { /* a single failed send is non-fatal; the next interval retries */ }
    }

    private ControlMessage BuildIdentity(MessageType type) => new()
    {
        Type = type,
        AppId = AppProtocol.AppId,
        Version = AppProtocol.Version,
        InstanceId = _instanceId,
        DeviceName = _deviceName,
        TcpPort = AppProtocol.TransferPort
    };

    public void Dispose()
    {
        try { _cts?.Cancel(); } catch { }
        try { _udp?.Dispose(); } catch { }
        try
        {
            Task[] tasks = new[] { _listenTask, _broadcastTask, _sweepTask }
                .Where(t => t is not null).Cast<Task>().ToArray();
            if (tasks.Length > 0) Task.WaitAll(tasks, TimeSpan.FromSeconds(2));
        }
        catch { }
        _cts?.Dispose();
    }
}
