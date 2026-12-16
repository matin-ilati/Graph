using System.Collections.Concurrent;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using Graph.Core.Models;
using Graph.Core.Protocol;

namespace Graph.Core.Discovery;

/// <summary>
/// Zero-config LAN discovery over UDP broadcast & multicast (no external servers required).
/// </summary>
public sealed class LanDiscoveryService : IDisposable
{
    public const int DiscoveryPort = 47201;
    private static readonly IPAddress MulticastGroup = IPAddress.Parse("239.255.47.42");

    private readonly ConcurrentDictionary<string, DiscoveredRoom> _discovered = new();
    private CancellationTokenSource? _cts;
    private UdpClient? _listener;
    private Func<LanBeaconPacket?>? _localBeaconProvider;

    public event Action<IReadOnlyList<DiscoveredRoom>>? RoomsUpdated;

    public void Start(Func<LanBeaconPacket?>? localBeaconProvider = null)
    {
        Stop();
        _localBeaconProvider = localBeaconProvider;
        _cts = new CancellationTokenSource();

        try
        {
            _listener = new UdpClient(AddressFamily.InterNetwork);
            _listener.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
            _listener.Client.Bind(new IPEndPoint(IPAddress.Any, DiscoveryPort));
            _listener.EnableBroadcast = true;
            try
            {
                _listener.JoinMulticastGroup(MulticastGroup);
            }
            catch
            {
                // Multicast optional; broadcast still works on most Wi-Fi/LAN segments.
            }

            _ = Task.Run(() => ReceiveLoopAsync(_listener, _cts.Token));
        }
        catch
        {
            // Port might already be bound by another local instance; fallback to send-only announcer.
        }

        _ = Task.Run(() => AnnounceAndPruneLoopAsync(_cts.Token));
    }

    public IReadOnlyList<DiscoveredRoom> GetActiveRooms()
    {
        var cutoff = DateTimeOffset.UtcNow.AddSeconds(-8);
        foreach (var kv in _discovered)
        {
            if (kv.Value.LastSeenUtc < cutoff)
                _discovered.TryRemove(kv.Key, out _);
        }

        return _discovered.Values
            .OrderByDescending(r => r.VoiceCount)
            .ThenBy(r => r.Name)
            .ToList();
    }

    public sealed record LocalInterfaceInfo(string Name, string IpAddress, bool IsVirtual);

    public static List<LocalInterfaceInfo> GetLocalInterfaces()
    {
        var list = new List<LocalInterfaceInfo>();
        try
        {
            foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (ni.OperationalStatus != OperationalStatus.Up || ni.NetworkInterfaceType == NetworkInterfaceType.Loopback)
                    continue;

                var desc = $"{ni.Name} {ni.Description}".ToLowerInvariant();
                var isVirtual = ni.NetworkInterfaceType == NetworkInterfaceType.Tunnel ||
                                desc.Contains("wsl") || desc.Contains("hyper-v") || desc.Contains("vethernet") ||
                                desc.Contains("vmware") || desc.Contains("virtualbox") || desc.Contains("docker") ||
                                desc.Contains("loopback");

                var hasGateway = ni.GetIPProperties().GatewayAddresses.Count > 0;
                foreach (var addr in ni.GetIPProperties().UnicastAddresses)
                {
                    if (addr.Address.AddressFamily != AddressFamily.InterNetwork || IPAddress.IsLoopback(addr.Address))
                        continue;

                    var ip = addr.Address.ToString();
                    if (ip.StartsWith("169.254.", StringComparison.Ordinal))
                        continue;

                    list.Add(new LocalInterfaceInfo(ni.Name, ip, isVirtual || !hasGateway));
                }
            }
        }
        catch
        {
        }

        return list
            .OrderBy(x => x.IsVirtual)
            .ThenByDescending(x => x.IpAddress.StartsWith("192.168.", StringComparison.Ordinal))
            .ThenBy(x => x.Name)
            .ToList();
    }

    public static string GetPreferredLocalIpAddress()
    {
        var interfaces = GetLocalInterfaces();
        return interfaces.FirstOrDefault()?.IpAddress ?? "127.0.0.1";
    }

    private async Task ReceiveLoopAsync(UdpClient client, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                var result = await client.ReceiveAsync(ct);
                if (!PacketCodec.TryDecodeLanBeacon(result.Buffer, out var beacon) || beacon is null)
                    continue;

                var entry = new DiscoveredRoom
                {
                    RoomId = beacon.RoomId,
                    Name = beacon.RoomName,
                    HostName = beacon.HostName,
                    HostIp = result.RemoteEndPoint.Address.ToString(),
                    Port = beacon.TcpPort,
                    MemberCount = beacon.MemberCount,
                    VoiceCount = beacon.VoiceCount,
                    RequiresInviteKey = true,
                    LastSeenUtc = DateTimeOffset.UtcNow
                };

                _discovered[beacon.RoomId] = entry;
                RoomsUpdated?.Invoke(GetActiveRooms());
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch
            {
                await Task.Delay(250, ct);
            }
        }
    }

    private async Task AnnounceAndPruneLoopAsync(CancellationToken ct)
    {
        using var sender = new UdpClient { EnableBroadcast = true };
        while (!ct.IsCancellationRequested)
        {
            try
            {
                var beacon = _localBeaconProvider?.Invoke();
                if (beacon is not null)
                {
                    var bytes = PacketCodec.EncodeLanBeacon(beacon);
                    await sender.SendAsync(bytes, new IPEndPoint(IPAddress.Broadcast, DiscoveryPort), ct);
                    try
                    {
                        await sender.SendAsync(bytes, new IPEndPoint(MulticastGroup, DiscoveryPort), ct);
                    }
                    catch
                    {
                    }
                }

                RoomsUpdated?.Invoke(GetActiveRooms());
                await Task.Delay(2000, ct);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch
            {
                await Task.Delay(2000, ct);
            }
        }
    }

    public void Stop()
    {
        try { _cts?.Cancel(); } catch { }
        try { _listener?.Dispose(); } catch { }
        _cts?.Dispose();
        _cts = null;
        _listener = null;
    }

    public void Dispose()
    {
        Stop();
    }
}
