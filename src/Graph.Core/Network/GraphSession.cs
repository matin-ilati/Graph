using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text;
using Graph.Core.Crypto;
using Graph.Core.Models;
using Graph.Core.Protocol;

namespace Graph.Core.Network;

/// <summary>
/// Manages an active encrypted Graph room session either as Host (LAN/Direct P2P),
/// Direct Client, or Relay-backed peer (for strict NATs on domestic networks).
/// </summary>
public sealed class GraphSession : IAsyncDisposable
{
    private const byte RelayTypeRegister = 1;
    private const byte RelayTypeForward = 2;

    private readonly PeerIdentity _localIdentity;
    private readonly RoomInfo _room;
    private readonly byte[] _chatKey;
    private readonly byte[] _voiceKey;
    private readonly string _relayToken;
    private readonly ulong _localSenderTag;

    private readonly ConcurrentDictionary<string, PeerConnection> _hostClients = new();
    private readonly ConcurrentDictionary<string, PeerState> _peers = new();
    private readonly ConcurrentDictionary<ulong, string> _tagToPeerId = new();
    private readonly ConcurrentDictionary<string, IncomingFileTransfer> _incomingFiles = new();

    private TcpListener? _tcpHostListener;
    private TcpClient? _tcpClient;
    private UdpClient? _udpSocket;
    private IPEndPoint? _remoteVoiceEndPoint;
    private CancellationTokenSource? _cts;

    private long _bytesSentWindow;
    private long _bytesRecvWindow;
    private long _totalBytesSent;
    private long _totalBytesRecv;
    private int _latestPingMs;
    private uint _voiceSequence;

    private string _localDisplayName;
    private string _localBio;
    private string _localAvatarColor;
    private string? _localAvatarDataUrl;
    private bool _inVoice;
    private bool _isMuted;
    private bool _isDeafened;
    private bool _isScreenSharing;

    public GraphSession(
        PeerIdentity localIdentity,
        RoomInfo room,
        string downloadsDirectory,
        string localBio = "",
        string localAvatarColor = "#3b82f6",
        string? localAvatarDataUrl = null)
    {
        _localIdentity = localIdentity;
        _localDisplayName = localIdentity.DisplayName;
        _localBio = localBio;
        _localAvatarColor = localAvatarColor;
        _localAvatarDataUrl = localAvatarDataUrl;
        _room = room;
        DownloadsDirectory = downloadsDirectory;
        Directory.CreateDirectory(downloadsDirectory);

        var roomKey = Convert.FromBase64String(room.RoomKeyBase64);
        _chatKey = GraphCrypto.DeriveSubKey(roomKey, "chat-control-v1");
        _voiceKey = GraphCrypto.DeriveSubKey(roomKey, "voice-media-v1");
        _relayToken = GraphCrypto.DeriveRelayRoutingToken(roomKey);
        _localSenderTag = PacketCodec.ComputeSenderTag(localIdentity.PeerId);

        _peers[localIdentity.PeerId] = new PeerState
        {
            PeerId = localIdentity.PeerId,
            DisplayName = _localDisplayName,
            Bio = _localBio,
            AvatarColor = _localAvatarColor,
            AvatarDataUrl = _localAvatarDataUrl,
            IsOnline = true
        };
    }

    public string DownloadsDirectory { get; }
    public RoomInfo Room => _room;
    public int ActualListenPort { get; private set; }
    public int ActualUdpPort { get; private set; }
    public bool IsConnected { get; private set; }

    public event Action<ChatMessage>? MessageReceived;
    public event Action<IReadOnlyList<PeerState>>? PeersChanged;
    public event Action<string, byte[]>? VoiceFrameReceived;
    public event Action<string, string, int, int, bool, byte[]>? ScreenFrameReceived;
    public event Action<NetworkTelemetry>? TelemetryUpdated;
    public event Action<bool>? ConnectionChanged;
    public event Action<string>? StatusMessage;

    public IReadOnlyList<PeerState> GetPeersSnapshot() => _peers.Values.OrderBy(p => p.DisplayName).ToList();

    public LanBeaconPacket? BuildLanBeacon()
    {
        if (!_room.IsHost || !IsConnected)
            return null;

        return new LanBeaconPacket(
            RoomId: _room.RoomId,
            RoomName: _room.Name,
            HostName: _localDisplayName,
            TcpPort: ActualListenPort,
            MemberCount: _peers.Count,
            VoiceCount: _peers.Values.Count(p => p.InVoice));
    }

    public async Task StartAsync(CancellationToken ct = default)
    {
        _cts = CancellationTokenSource.CreateLinkedTokenSource(ct);

        if (_room.IsHost && _room.Mode != RoomConnectionMode.Relay)
        {
            await StartDirectHostAsync(_cts.Token);
            try
            {
                _udpSocket = new UdpClient(ActualListenPort);
                ActualUdpPort = ActualListenPort;
            }
            catch
            {
                _udpSocket = new UdpClient(0);
                ActualUdpPort = ((IPEndPoint)_udpSocket.Client.LocalEndPoint!).Port;
            }
            StatusMessage?.Invoke($"Hosting room on port {ActualListenPort} (UDP {ActualUdpPort})");
            ConnectionChanged?.Invoke(true);
            _ = Task.Run(() => UdpReceiveLoopAsync(_udpSocket, _cts.Token));
            _ = Task.Run(() => TelemetryLoopAsync(_cts.Token));
        }
        else if (_room.Mode == RoomConnectionMode.Relay)
        {
            _udpSocket = new UdpClient(0);
            ActualUdpPort = ((IPEndPoint)_udpSocket.Client.LocalEndPoint!).Port;
            _ = Task.Run(() => UdpReceiveLoopAsync(_udpSocket, _cts.Token));
            _ = Task.Run(() => TelemetryLoopAsync(_cts.Token));
            await ConnectViaRelayAsync(_cts.Token);
        }
        else
        {
            _udpSocket = new UdpClient(0);
            ActualUdpPort = ((IPEndPoint)_udpSocket.Client.LocalEndPoint!).Port;
            _ = Task.Run(() => UdpReceiveLoopAsync(_udpSocket, _cts.Token));
            _ = Task.Run(() => TelemetryLoopAsync(_cts.Token));
            await ConnectDirectClientAsync(_cts.Token);
        }
    }

    private Task StartDirectHostAsync(CancellationToken ct)
    {
        var port = _room.HostPort > 0 ? _room.HostPort : 47200;
        _tcpHostListener = new TcpListener(IPAddress.Any, port);
        try
        {
            _tcpHostListener.Start();
        }
        catch (SocketException)
        {
            _tcpHostListener = new TcpListener(IPAddress.Any, 0);
            _tcpHostListener.Start();
        }

        ActualListenPort = ((IPEndPoint)_tcpHostListener.LocalEndpoint).Port;
        _room.HostPort = ActualListenPort;
        IsConnected = true;

        _ = Task.Run(() => HostAcceptLoopAsync(_tcpHostListener, ct));
        PeersChanged?.Invoke(GetPeersSnapshot());
        return Task.CompletedTask;
    }

    private async Task ConnectDirectClientAsync(CancellationToken ct)
    {
        _tcpClient = new TcpClient { NoDelay = true };
        using var connectCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        connectCts.CancelAfter(TimeSpan.FromSeconds(5));
        try
        {
            await _tcpClient.ConnectAsync(_room.HostAddress, _room.HostPort, connectCts.Token);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            _tcpClient.Dispose();
            _tcpClient = null;
            throw new TimeoutException($"Cannot reach {_room.HostAddress}:{_room.HostPort}. Check Windows Firewall on host, ensure same Wi-Fi/LAN, or use Relay.");
        }
        catch (SocketException ex)
        {
            _tcpClient.Dispose();
            _tcpClient = null;
            throw new InvalidOperationException($"Cannot connect to {_room.HostAddress}:{_room.HostPort} ({ex.SocketErrorCode}).");
        }

        _remoteVoiceEndPoint = new IPEndPoint(
            ((IPEndPoint)_tcpClient.Client.RemoteEndPoint!).Address,
            _room.HostPort);

        var stream = _tcpClient.GetStream();
        await SendHelloAsync(stream, ct);
        IsConnected = true;
        ConnectionChanged?.Invoke(true);
        StatusMessage?.Invoke($"Connected directly to {_room.HostAddress}:{_room.HostPort}");

        _ = Task.Run(() => ClientReadLoopAsync(stream, isRelay: false, ct));
        _ = Task.Run(() => PingLoopAsync(stream, isRelay: false, ct));
    }

    private async Task ConnectViaRelayAsync(CancellationToken ct)
    {
        var relayHost = string.IsNullOrWhiteSpace(_room.RelayAddress) ? _room.HostAddress : _room.RelayAddress;
        var relayPort = _room.RelayPort > 0 ? _room.RelayPort : 47210;

        _tcpClient = new TcpClient { NoDelay = true };
        using var connectCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        connectCts.CancelAfter(TimeSpan.FromSeconds(5));
        try
        {
            await _tcpClient.ConnectAsync(relayHost, relayPort, connectCts.Token);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            _tcpClient.Dispose();
            _tcpClient = null;
            throw new TimeoutException($"Cannot reach Relay {relayHost}:{relayPort}.");
        }

        var stream = _tcpClient.GetStream();

        // Register blindly with relay using routing token (relay cannot read room key or messages)
        var tokenBytes = Encoding.UTF8.GetBytes(_relayToken);
        await PacketCodec.WritePlainFrameAsync(stream, RelayTypeRegister, tokenBytes, ct);

        await SendControlViaRelayAsync(stream, ControlPacketType.Hello, PacketCodec.SerializeJson(
            new HelloPayload(_localIdentity.PeerId, _localDisplayName, _localIdentity.PublicKeyBase64, ActualUdpPort, _localBio, _localAvatarColor, _localAvatarDataUrl)), ct);

        IsConnected = true;
        ConnectionChanged?.Invoke(true);
        StatusMessage?.Invoke($"Connected via encrypted Relay {relayHost}:{relayPort}");
        _ = Task.Run(() => ClientReadLoopAsync(stream, isRelay: true, ct));
        _ = Task.Run(() => PingLoopAsync(stream, isRelay: true, ct));
    }

    private async Task HostAcceptLoopAsync(TcpListener listener, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                var client = await listener.AcceptTcpClientAsync(ct);
                client.NoDelay = true;
                _ = Task.Run(() => HandleHostPeerAsync(client, ct));
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch
            {
                await Task.Delay(150, ct);
            }
        }
    }

    private async Task HandleHostPeerAsync(TcpClient client, CancellationToken ct)
    {
        var stream = client.GetStream();
        string? peerId = null;

        try
        {
            while (!ct.IsCancellationRequested)
            {
                var env = await PacketCodec.ReadEncryptedControlAsync(stream, _chatKey, ct);
                if (env is null)
                    break;

                TrackRecv(env.Payload.Length + 32);

                switch (env.Type)
                {
                    case ControlPacketType.Hello:
                    {
                        var hello = PacketCodec.DeserializeJson<HelloPayload>(env.Payload);
                        if (hello is null)
                            break;

                        peerId = hello.PeerId;
                        var remoteIp = ((IPEndPoint)client.Client.RemoteEndPoint!).Address;
                        var udpEp = hello.UdpListenPort > 0 ? new IPEndPoint(remoteIp, hello.UdpListenPort) : null;

                        var conn = new PeerConnection(peerId, client, stream, udpEp);
                        _hostClients[peerId] = conn;
                        _tagToPeerId[PacketCodec.ComputeSenderTag(peerId)] = peerId;
                        _peers[peerId] = new PeerState
                        {
                            PeerId = peerId,
                            DisplayName = hello.DisplayName,
                            Bio = hello.Bio,
                            AvatarColor = string.IsNullOrWhiteSpace(hello.AvatarColor) ? "#3b82f6" : hello.AvatarColor,
                            AvatarDataUrl = hello.AvatarDataUrl,
                            IsOnline = true
                        };

                        await BroadcastRoomStateAsync(ct);
                        PeersChanged?.Invoke(GetPeersSnapshot());
                        break;
                    }
                    case ControlPacketType.ProfileUpdate:
                    {
                        var prof = PacketCodec.DeserializeJson<ProfileUpdatePayload>(env.Payload);
                        if (prof is not null && peerId is not null && _peers.TryGetValue(peerId, out var ps))
                        {
                            ps.DisplayName = prof.DisplayName;
                            ps.Bio = prof.Bio;
                            ps.AvatarColor = prof.AvatarColor;
                            ps.AvatarDataUrl = prof.AvatarDataUrl;
                            await BroadcastRoomStateAsync(ct);
                            PeersChanged?.Invoke(GetPeersSnapshot());
                        }
                        break;
                    }
                    case ControlPacketType.Ping:
                    {
                        await PacketCodec.WriteEncryptedControlAsync(stream, _chatKey,
                            new ControlEnvelope(ControlPacketType.Pong, _localIdentity.PeerId, env.TimestampMs, env.Payload), ct);
                        break;
                    }
                    case ControlPacketType.VoiceControl:
                    {
                        var vc = PacketCodec.DeserializeJson<VoiceControlPayload>(env.Payload);
                        if (vc is not null && peerId is not null && _peers.TryGetValue(peerId, out var ps))
                        {
                            ps.InVoice = vc.InVoice;
                            ps.IsMuted = vc.IsMuted;
                            ps.IsDeafened = vc.IsDeafened;
                            ps.IsScreenSharing = vc.IsScreenSharing;
                            if (vc.UdpPort > 0 && _hostClients.TryGetValue(peerId, out var c))
                            {
                                var remoteIp = ((IPEndPoint)client.Client.RemoteEndPoint!).Address;
                                c.UdpEndPoint = new IPEndPoint(remoteIp, vc.UdpPort);
                            }
                            await BroadcastRoomStateAsync(ct);
                            PeersChanged?.Invoke(GetPeersSnapshot());
                        }
                        break;
                    }
                    case ControlPacketType.ScreenFrame:
                    {
                        var sf = PacketCodec.DeserializeJson<ScreenFramePayload>(env.Payload);
                        if (sf is not null && peerId is not null)
                        {
                            var senderName = _peers.TryGetValue(peerId, out var ps) ? ps.DisplayName : peerId;
                            if (ps is not null) ps.IsScreenSharing = !sf.IsStop;
                            ScreenFrameReceived?.Invoke(peerId, senderName, sf.Width, sf.Height, sf.IsStop, sf.JpegBytes);
                            await BroadcastToOtherHostClientsAsync(peerId, env, ct);
                        }
                        break;
                    }
                    case ControlPacketType.ChatMessage:
                    {
                        var msg = PacketCodec.DeserializeJson<ChatMessage>(env.Payload);
                        if (msg is not null)
                        {
                            msg.IsOutgoing = false;
                            msg.RoomId = _room.RoomId;
                            MessageReceived?.Invoke(msg);
                            await BroadcastToOtherHostClientsAsync(peerId, env, ct);
                        }
                        break;
                    }
                    case ControlPacketType.FileOffer:
                    {
                        var offer = PacketCodec.DeserializeJson<FileOfferPayload>(env.Payload);
                        if (offer is not null)
                        {
                            HandleIncomingFileOffer(env.SenderId, offer);
                            await BroadcastToOtherHostClientsAsync(peerId, env, ct);
                        }
                        break;
                    }
                    case ControlPacketType.FileChunk:
                    {
                        var chunk = PacketCodec.DeserializeJson<FileChunkPayload>(env.Payload);
                        if (chunk is not null)
                        {
                            HandleIncomingFileChunk(chunk);
                            await BroadcastToOtherHostClientsAsync(peerId, env, ct);
                        }
                        break;
                    }
                }
            }
        }
        catch
        {
        }
        finally
        {
            if (peerId is not null)
            {
                _hostClients.TryRemove(peerId, out _);
                _peers.TryRemove(peerId, out _);
                _ = BroadcastRoomStateAsync(CancellationToken.None);
                PeersChanged?.Invoke(GetPeersSnapshot());
            }
            client.Dispose();
        }
    }

    private async Task ClientReadLoopAsync(NetworkStream stream, bool isRelay, CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                ControlEnvelope? env;
                if (isRelay)
                {
                    var frame = await PacketCodec.ReadPlainFrameAsync(stream, ct);
                    if (frame is null)
                        break;
                    if (frame.Value.Type != RelayTypeForward)
                        continue;

                    var decrypted = GraphCrypto.DecryptAead(_chatKey, frame.Value.Payload);
                    env = PacketCodec.DeserializeControlEnvelope(decrypted);
                }
                else
                {
                    env = await PacketCodec.ReadEncryptedControlAsync(stream, _chatKey, ct);
                    if (env is null)
                        break;
                }

                TrackRecv(env.Payload.Length + 32);

                switch (env.Type)
                {
                    case ControlPacketType.Hello when isRelay:
                    {
                        var hello = PacketCodec.DeserializeJson<HelloPayload>(env.Payload);
                        if (hello is not null && hello.PeerId != _localIdentity.PeerId)
                        {
                            _tagToPeerId[PacketCodec.ComputeSenderTag(hello.PeerId)] = hello.PeerId;
                            var isNew = !_peers.ContainsKey(hello.PeerId);
                            _peers[hello.PeerId] = new PeerState
                            {
                                PeerId = hello.PeerId,
                                DisplayName = hello.DisplayName,
                                Bio = hello.Bio,
                                AvatarColor = string.IsNullOrWhiteSpace(hello.AvatarColor) ? "#3b82f6" : hello.AvatarColor,
                                AvatarDataUrl = hello.AvatarDataUrl,
                                IsOnline = true,
                                InVoice = _peers.TryGetValue(hello.PeerId, out var prev) && prev.InVoice
                            };
                            PeersChanged?.Invoke(GetPeersSnapshot());
                            if (isNew)
                            {
                                await SendControlAsync(ControlPacketType.VoiceControl,
                                    PacketCodec.SerializeJson(new VoiceControlPayload(_inVoice, _isMuted, _isDeafened, ActualUdpPort, _isScreenSharing)), ct);
                            }
                        }
                        break;
                    }
                    case ControlPacketType.RoomState:
                    {
                        var state = PacketCodec.DeserializeJson<RoomStatePayload>(env.Payload);
                        if (state is not null)
                        {
                            _room.Name = state.RoomName;
                            _peers.Clear();
                            foreach (var peer in state.Peers)
                            {
                                _peers[peer.PeerId] = peer;
                                _tagToPeerId[PacketCodec.ComputeSenderTag(peer.PeerId)] = peer.PeerId;
                            }
                            PeersChanged?.Invoke(GetPeersSnapshot());
                        }
                        break;
                    }
                    case ControlPacketType.VoiceControl when isRelay:
                    {
                        var vc = PacketCodec.DeserializeJson<VoiceControlPayload>(env.Payload);
                        if (vc is not null && _peers.TryGetValue(env.SenderId, out var ps))
                        {
                            ps.InVoice = vc.InVoice;
                            ps.IsMuted = vc.IsMuted;
                            ps.IsDeafened = vc.IsDeafened;
                            ps.IsScreenSharing = vc.IsScreenSharing;
                            PeersChanged?.Invoke(GetPeersSnapshot());
                        }
                        break;
                    }
                    case ControlPacketType.Pong:
                    {
                        var rtt = (int)Math.Max(1, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - env.TimestampMs);
                        _latestPingMs = rtt;
                        if (_peers.TryGetValue(_localIdentity.PeerId, out var self))
                            self.PingMs = rtt;
                        break;
                    }
                    case ControlPacketType.ChatMessage:
                    {
                        var msg = PacketCodec.DeserializeJson<ChatMessage>(env.Payload);
                        if (msg is not null && msg.SenderId != _localIdentity.PeerId)
                        {
                            msg.IsOutgoing = false;
                            msg.RoomId = _room.RoomId;
                            MessageReceived?.Invoke(msg);
                        }
                        break;
                    }
                    case ControlPacketType.FileOffer:
                    {
                        var offer = PacketCodec.DeserializeJson<FileOfferPayload>(env.Payload);
                        if (offer is not null && env.SenderId != _localIdentity.PeerId)
                            HandleIncomingFileOffer(env.SenderId, offer);
                        break;
                    }
                    case ControlPacketType.FileChunk:
                    {
                        var chunk = PacketCodec.DeserializeJson<FileChunkPayload>(env.Payload);
                        if (chunk is not null && env.SenderId != _localIdentity.PeerId)
                            HandleIncomingFileChunk(chunk);
                        break;
                    }
                    case ControlPacketType.ScreenFrame:
                    {
                        var sf = PacketCodec.DeserializeJson<ScreenFramePayload>(env.Payload);
                        if (sf is not null && env.SenderId != _localIdentity.PeerId)
                        {
                            var senderName = _peers.TryGetValue(env.SenderId, out var ps) ? ps.DisplayName : env.SenderId;
                            if (ps is not null) ps.IsScreenSharing = !sf.IsStop;
                            ScreenFrameReceived?.Invoke(env.SenderId, senderName, sf.Width, sf.Height, sf.IsStop, sf.JpegBytes);
                        }
                        break;
                    }
                    case ControlPacketType.ProfileUpdate when isRelay:
                    {
                        var prof = PacketCodec.DeserializeJson<ProfileUpdatePayload>(env.Payload);
                        if (prof is not null && _peers.TryGetValue(env.SenderId, out var ps))
                        {
                            ps.DisplayName = prof.DisplayName;
                            ps.Bio = prof.Bio;
                            ps.AvatarColor = prof.AvatarColor;
                            ps.AvatarDataUrl = prof.AvatarDataUrl;
                            PeersChanged?.Invoke(GetPeersSnapshot());
                        }
                        break;
                    }
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            StatusMessage?.Invoke($"Disconnected: {ex.Message}");
        }
        finally
        {
            IsConnected = false;
            ConnectionChanged?.Invoke(false);
        }
    }

    private async Task UdpReceiveLoopAsync(UdpClient udp, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                var res = await udp.ReceiveAsync(ct);
                TrackRecv(res.Buffer.Length);

                if (!PacketCodec.TryDecodeVoiceUdpPacket(_voiceKey, res.Buffer, out var packet) || packet is null)
                    continue;

                if (packet.SenderTag == _localSenderTag)
                    continue;

                if (_tagToPeerId.TryGetValue(packet.SenderTag, out var peerId))
                {
                    if (_peers.TryGetValue(peerId, out var ps))
                    {
                        ps.IsSpeaking = packet.IsSpeaking;
                        ps.InVoice = true;
                    }

                    VoiceFrameReceived?.Invoke(peerId, packet.OpusFrame);

                    // If we are the direct host, forward this encrypted voice packet to all other voice peers!
                    if (_room.IsHost && _room.Mode != RoomConnectionMode.Relay)
                    {
                        foreach (var kv in _hostClients)
                        {
                            if (kv.Key == peerId || kv.Value.UdpEndPoint is null)
                                continue;
                            if (_peers.TryGetValue(kv.Key, out var targetPeer) && targetPeer.InVoice && !targetPeer.IsDeafened)
                            {
                                await udp.SendAsync(res.Buffer, kv.Value.UdpEndPoint, ct);
                                TrackSent(res.Buffer.Length);
                            }
                        }
                    }
                }
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch
            {
                await Task.Delay(20, ct);
            }
        }
    }

    public async Task SendChatMessageAsync(ChatMessage message, CancellationToken ct = default)
    {
        message.RoomId = _room.RoomId;
        message.SenderId = _localIdentity.PeerId;
        message.SenderName = _localDisplayName;
        message.TimestampUtc = DateTimeOffset.UtcNow;
        message.IsOutgoing = true;

        var payload = PacketCodec.SerializeJson(message);
        await SendControlAsync(ControlPacketType.ChatMessage, payload, ct);
    }

    public async Task UpdateLocalProfileAsync(string displayName, string bio, string avatarColor, string? avatarDataUrl, CancellationToken ct = default)
    {
        _localDisplayName = string.IsNullOrWhiteSpace(displayName) ? _localDisplayName : displayName.Trim();
        _localBio = bio ?? "";
        _localAvatarColor = string.IsNullOrWhiteSpace(avatarColor) ? "#3b82f6" : avatarColor;
        _localAvatarDataUrl = avatarDataUrl;

        if (_peers.TryGetValue(_localIdentity.PeerId, out var self))
        {
            self.DisplayName = _localDisplayName;
            self.Bio = _localBio;
            self.AvatarColor = _localAvatarColor;
            self.AvatarDataUrl = _localAvatarDataUrl;
        }

        if (_room.IsHost && _room.Mode != RoomConnectionMode.Relay)
        {
            await BroadcastRoomStateAsync(ct);
        }
        else
        {
            var payload = PacketCodec.SerializeJson(new ProfileUpdatePayload(_localDisplayName, _localBio, _localAvatarColor, _localAvatarDataUrl));
            await SendControlAsync(ControlPacketType.ProfileUpdate, payload, ct);
        }

        PeersChanged?.Invoke(GetPeersSnapshot());
    }

    public async Task SendFileAsync(string filePath, CancellationToken ct = default)
    {
        var bytes = await File.ReadAllBytesAsync(filePath, ct);
        var fileName = Path.GetFileName(filePath);
        var sha = GraphCrypto.ComputeSha256Hex(bytes);
        const int chunkSize = 32 * 1024;
        var totalChunks = Math.Max(1, (int)Math.Ceiling(bytes.Length / (double)chunkSize));
        var transferId = Guid.NewGuid().ToString("N");
        var msgId = Guid.NewGuid().ToString("N");

        var offer = new FileOfferPayload(transferId, msgId, fileName, bytes.Length, sha, totalChunks);
        await SendControlAsync(ControlPacketType.FileOffer, PacketCodec.SerializeJson(offer), ct);

        for (int i = 0; i < totalChunks; i++)
        {
            var offset = i * chunkSize;
            var count = Math.Min(chunkSize, bytes.Length - offset);
            var chunkData = count > 0 ? bytes.AsSpan(offset, count).ToArray() : Array.Empty<byte>();
            await SendControlAsync(ControlPacketType.FileChunk,
                PacketCodec.SerializeJson(new FileChunkPayload(transferId, i, chunkData)), ct);
        }
    }

    public async Task SetVoiceStateAsync(bool inVoice, bool isMuted, bool isDeafened, bool isScreenSharing = false, CancellationToken ct = default)
    {
        _inVoice = inVoice;
        _isMuted = isMuted;
        _isDeafened = isDeafened;
        _isScreenSharing = inVoice && isScreenSharing;

        if (_peers.TryGetValue(_localIdentity.PeerId, out var self))
        {
            self.InVoice = inVoice;
            self.IsMuted = isMuted;
            self.IsDeafened = isDeafened;
            self.IsScreenSharing = _isScreenSharing;
            if (!inVoice || isMuted)
                self.IsSpeaking = false;
        }

        if (_room.IsHost && _room.Mode != RoomConnectionMode.Relay)
        {
            await BroadcastRoomStateAsync(ct);
        }
        else
        {
            await SendControlAsync(ControlPacketType.VoiceControl,
                PacketCodec.SerializeJson(new VoiceControlPayload(inVoice, isMuted, isDeafened, ActualUdpPort, _isScreenSharing)), ct);
        }

        PeersChanged?.Invoke(GetPeersSnapshot());
    }

    public async Task SendScreenFrameAsync(int width, int height, byte[] jpegBytes, bool isStop = false, CancellationToken ct = default)
    {
        var payload = PacketCodec.SerializeJson(new ScreenFramePayload(width, height, isStop, jpegBytes));
        await SendControlAsync(ControlPacketType.ScreenFrame, payload, ct);
    }

    public async Task SendVoiceFrameAsync(byte[] opusFrame, bool isSpeaking, CancellationToken ct = default)
    {
        if (!_inVoice || _isMuted || _udpSocket is null)
            return;

        if (_peers.TryGetValue(_localIdentity.PeerId, out var self))
            self.IsSpeaking = isSpeaking;

        var seq = Interlocked.Increment(ref _voiceSequence);
        var ts = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var datagram = PacketCodec.EncodeVoiceUdpPacket(_voiceKey,
            new VoiceUdpPacket(_localSenderTag, seq, ts, isSpeaking, opusFrame));

        if (_room.IsHost && _room.Mode != RoomConnectionMode.Relay)
        {
            foreach (var kv in _hostClients)
            {
                if (kv.Value.UdpEndPoint is not null &&
                    _peers.TryGetValue(kv.Key, out var peer) && peer.InVoice && !peer.IsDeafened)
                {
                    await _udpSocket.SendAsync(datagram, kv.Value.UdpEndPoint, ct);
                    TrackSent(datagram.Length);
                }
            }
        }
        else if (_room.Mode != RoomConnectionMode.Relay && _remoteVoiceEndPoint is not null)
        {
            // Direct client sends voice UDP to host's voice port (or TCP fallback if needed).
            // Note: Host binds UDP dynamically, so direct host includes its UDP port or relays via host TCP port.
            await _udpSocket.SendAsync(datagram, _remoteVoiceEndPoint, ct);
            TrackSent(datagram.Length);
        }
        else if (_room.Mode == RoomConnectionMode.Relay && _tcpClient?.Connected == true)
        {
            // In strict NAT Relay mode, voice frames ride inside the encrypted relay channel cleanly.
            var stream = _tcpClient.GetStream();
            await PacketCodec.WritePlainFrameAsync(stream, RelayTypeForward, datagram, ct);
            TrackSent(datagram.Length + 5);
        }
    }

    private async Task SendControlAsync(ControlPacketType type, byte[] payload, CancellationToken ct)
    {
        var env = new ControlEnvelope(type, _localIdentity.PeerId, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), payload);

        if (_room.IsHost && _room.Mode != RoomConnectionMode.Relay)
        {
            await BroadcastToOtherHostClientsAsync(null, env, ct);
            return;
        }

        if (_tcpClient?.Connected != true)
            return;

        var stream = _tcpClient.GetStream();
        if (_room.Mode == RoomConnectionMode.Relay)
            await SendControlViaRelayAsync(stream, type, payload, ct);
        else
            await PacketCodec.WriteEncryptedControlAsync(stream, _chatKey, env, ct);

        TrackSent(payload.Length + 32);
    }

    private async Task SendHelloAsync(NetworkStream stream, CancellationToken ct)
    {
        var hello = new HelloPayload(_localIdentity.PeerId, _localDisplayName, _localIdentity.PublicKeyBase64, ActualUdpPort, _localBio, _localAvatarColor, _localAvatarDataUrl);
        var env = new ControlEnvelope(ControlPacketType.Hello, _localIdentity.PeerId, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
            PacketCodec.SerializeJson(hello));
        await PacketCodec.WriteEncryptedControlAsync(stream, _chatKey, env, ct);
    }

    private async Task SendControlViaRelayAsync(NetworkStream stream, ControlPacketType type, byte[] payload, CancellationToken ct)
    {
        var env = new ControlEnvelope(type, _localIdentity.PeerId, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), payload);
        var sealedBytes = GraphCrypto.EncryptAead(_chatKey, PacketCodec.SerializeControlEnvelope(env));
        await PacketCodec.WritePlainFrameAsync(stream, RelayTypeForward, sealedBytes, ct);
    }

    private async Task BroadcastRoomStateAsync(CancellationToken ct)
    {
        var payload = PacketCodec.SerializeJson(new RoomStatePayload(_room.RoomId, _room.Name, GetPeersSnapshot().ToList()));
        var env = new ControlEnvelope(ControlPacketType.RoomState, _localIdentity.PeerId, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), payload);
        await BroadcastToOtherHostClientsAsync(null, env, ct);
    }

    private async Task BroadcastToOtherHostClientsAsync(string? excludePeerId, ControlEnvelope env, CancellationToken ct)
    {
        foreach (var kv in _hostClients)
        {
            if (kv.Key == excludePeerId)
                continue;
            try
            {
                await PacketCodec.WriteEncryptedControlAsync(kv.Value.Stream, _chatKey, env, ct);
                TrackSent(env.Payload.Length + 32);
            }
            catch
            {
            }
        }
    }

    private async Task PingLoopAsync(NetworkStream stream, bool isRelay, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested && _tcpClient?.Connected == true)
        {
            try
            {
                if (!isRelay)
                {
                    var env = new ControlEnvelope(ControlPacketType.Ping, _localIdentity.PeerId,
                        DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), Array.Empty<byte>());
                    await PacketCodec.WriteEncryptedControlAsync(stream, _chatKey, env, ct);
                }
                await Task.Delay(3000, ct);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch
            {
                await Task.Delay(3000, ct);
            }
        }
    }

    private async Task TelemetryLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(1000, ct);
                var sent = Interlocked.Exchange(ref _bytesSentWindow, 0);
                var recv = Interlocked.Exchange(ref _bytesRecvWindow, 0);

                TelemetryUpdated?.Invoke(new NetworkTelemetry
                {
                    PingMs = _latestPingMs,
                    UploadKbps = Math.Round((sent * 8.0) / 1000.0, 1),
                    DownloadKbps = Math.Round((recv * 8.0) / 1000.0, 1),
                    TotalBytesSent = Interlocked.Read(ref _totalBytesSent),
                    TotalBytesReceived = Interlocked.Read(ref _totalBytesRecv),
                    Mode = _room.Mode,
                    ActiveVoicePeers = _peers.Values.Count(p => p.InVoice),
                    IsConnected = IsConnected
                });
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch
            {
            }
        }
    }

    private void HandleIncomingFileOffer(string senderId, FileOfferPayload offer)
    {
        _incomingFiles[offer.TransferId] = new IncomingFileTransfer(senderId, offer);
    }

    private void HandleIncomingFileChunk(FileChunkPayload chunk)
    {
        if (!_incomingFiles.TryGetValue(chunk.TransferId, out var transfer))
            return;

        transfer.Chunks[chunk.ChunkIndex] = chunk.Data;
        if (transfer.Chunks.Count >= transfer.Offer.TotalChunks)
        {
            _incomingFiles.TryRemove(chunk.TransferId, out _);
            using var ms = new MemoryStream();
            for (int i = 0; i < transfer.Offer.TotalChunks; i++)
            {
                if (transfer.Chunks.TryGetValue(i, out var data))
                    ms.Write(data);
            }

            var allBytes = ms.ToArray();
            var actualSha = GraphCrypto.ComputeSha256Hex(allBytes);
            if (!string.Equals(actualSha, transfer.Offer.Sha256Hex, StringComparison.OrdinalIgnoreCase))
                return;

            var safeName = Path.GetFileName(transfer.Offer.FileName);
            var destPath = Path.Combine(DownloadsDirectory, $"{DateTimeOffset.UtcNow:yyyyMMdd_HHmmss}_{safeName}");
            File.WriteAllBytes(destPath, allBytes);

            var senderName = _peers.TryGetValue(transfer.SenderId, out var p) ? p.DisplayName : transfer.SenderId;
            MessageReceived?.Invoke(new ChatMessage
            {
                MessageId = transfer.Offer.MessageId,
                RoomId = _room.RoomId,
                SenderId = transfer.SenderId,
                SenderName = senderName,
                Kind = ChatMessageKind.File,
                Text = safeName,
                AttachmentName = safeName,
                AttachmentSize = allBytes.Length,
                AttachmentSha256 = actualSha,
                AttachmentLocalPath = destPath,
                TimestampUtc = DateTimeOffset.UtcNow,
                IsOutgoing = false
            });
        }
    }

    private void TrackSent(int bytes)
    {
        Interlocked.Add(ref _bytesSentWindow, bytes);
        Interlocked.Add(ref _totalBytesSent, bytes);
    }

    private void TrackRecv(int bytes)
    {
        Interlocked.Add(ref _bytesRecvWindow, bytes);
        Interlocked.Add(ref _totalBytesRecv, bytes);
    }

    public async ValueTask DisposeAsync()
    {
        IsConnected = false;
        try { _cts?.Cancel(); } catch { }
        try { _tcpHostListener?.Stop(); } catch { }
        try { _tcpClient?.Dispose(); } catch { }
        try { _udpSocket?.Dispose(); } catch { }
        foreach (var c in _hostClients.Values)
        {
            try { c.Client.Dispose(); } catch { }
        }
        _hostClients.Clear();
        _cts?.Dispose();
        await Task.CompletedTask;
    }

    private sealed class PeerConnection(string peerId, TcpClient client, NetworkStream stream, IPEndPoint? udpEndPoint)
    {
        public string PeerId { get; } = peerId;
        public TcpClient Client { get; } = client;
        public NetworkStream Stream { get; } = stream;
        public IPEndPoint? UdpEndPoint { get; set; } = udpEndPoint;
    }

    private sealed class IncomingFileTransfer(string senderId, FileOfferPayload offer)
    {
        public string SenderId { get; } = senderId;
        public FileOfferPayload Offer { get; } = offer;
        public ConcurrentDictionary<int, byte[]> Chunks { get; } = new();
    }
}
