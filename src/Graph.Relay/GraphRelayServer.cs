using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text;
using Graph.Core.Protocol;

namespace Graph.Relay;

/// <summary>
/// Ultra-lightweight blind packet relay for friends behind strict NATs on domestic networks.
/// Reads only the room routing token; never sees room keys, usernames, text, or voice plaintext.
/// </summary>
public sealed class GraphRelayServer : IAsyncDisposable
{
    private const byte RelayTypeRegister = 1;
    private const byte RelayTypeForward = 2;

    private readonly TcpListener _listener;
    private readonly ConcurrentDictionary<string, ConcurrentDictionary<Guid, RelayPeer>> _rooms = new();
    private CancellationTokenSource? _cts;

    public GraphRelayServer(int port = 47210)
    {
        _listener = new TcpListener(IPAddress.Any, port);
    }

    public int ActualPort { get; private set; }
    public int ActiveRoomCount => _rooms.Count;

    public void Start()
    {
        _cts = new CancellationTokenSource();
        _listener.Start();
        ActualPort = ((IPEndPoint)_listener.LocalEndpoint).Port;
        _ = Task.Run(() => AcceptLoopAsync(_cts.Token));
    }

    private async Task AcceptLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                var client = await _listener.AcceptTcpClientAsync(ct);
                client.NoDelay = true;
                client.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.KeepAlive, true);
                _ = Task.Run(() => HandleClientAsync(client, ct));
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch
            {
                await Task.Delay(50, ct);
            }
        }
    }

    private async Task HandleClientAsync(TcpClient client, CancellationToken ct)
    {
        var peerGuid = Guid.NewGuid();
        string? roomToken = null;
        var stream = client.GetStream();
        var peer = new RelayPeer(stream);

        try
        {
            while (!ct.IsCancellationRequested)
            {
                var frame = await PacketCodec.ReadPlainFrameAsync(stream, ct);
                if (frame is null)
                    break;

                if (frame.Value.Type == RelayTypeRegister)
                {
                    roomToken = Encoding.UTF8.GetString(frame.Value.Payload).Trim();
                    if (string.IsNullOrWhiteSpace(roomToken) || roomToken.Length > 128)
                        break;

                    var bucket = _rooms.GetOrAdd(roomToken, _ => new ConcurrentDictionary<Guid, RelayPeer>());
                    bucket[peerGuid] = peer;
                }
                else if (frame.Value.Type == RelayTypeForward && roomToken is not null)
                {
                    if (_rooms.TryGetValue(roomToken, out var bucket))
                    {
                        foreach (var kv in bucket)
                        {
                            if (kv.Key == peerGuid)
                                continue;
                            await kv.Value.SendForwardAsync(frame.Value.Payload, ct);
                        }
                    }
                }
            }
        }
        catch
        {
        }
        finally
        {
            if (roomToken is not null && _rooms.TryGetValue(roomToken, out var bucket))
            {
                bucket.TryRemove(peerGuid, out _);
                if (bucket.IsEmpty)
                    _rooms.TryRemove(roomToken, out _);
            }
            peer.Dispose();
            client.Dispose();
        }
    }

    public ValueTask DisposeAsync()
    {
        try { _cts?.Cancel(); } catch { }
        try { _listener.Stop(); } catch { }
        _cts?.Dispose();
        return ValueTask.CompletedTask;
    }

    private sealed class RelayPeer(NetworkStream stream) : IDisposable
    {
        private readonly SemaphoreSlim _writeLock = new(1, 1);

        public async Task SendForwardAsync(byte[] payload, CancellationToken ct)
        {
            await _writeLock.WaitAsync(ct);
            try
            {
                await PacketCodec.WritePlainFrameAsync(stream, RelayTypeForward, payload, ct);
            }
            catch
            {
            }
            finally
            {
                _writeLock.Release();
            }
        }

        public void Dispose() => _writeLock.Dispose();
    }
}
