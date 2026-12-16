using Graph.Core.Crypto;
using Graph.Core.Models;
using Graph.Core.Network;
using Graph.Relay;
using Xunit;

namespace Graph.Tests;

public class NetworkAndRelayTests
{
    [Fact]
    public async Task DirectHostAndClient_ExchangeEncryptedChatMessages()
    {
        var key = Convert.ToBase64String(GraphCrypto.GenerateRoomKey());
        var hostId = GraphCrypto.GenerateIdentity("HostUser");
        var guestId = GraphCrypto.GenerateIdentity("GuestUser");

        var hostRoom = new RoomInfo
        {
            RoomId = "direct-test",
            Name = "Direct Test",
            HostAddress = "127.0.0.1",
            HostPort = 0, // Ephemeral
            RoomKeyBase64 = key,
            Mode = RoomConnectionMode.LanDirect,
            IsHost = true
        };

        var dlDir = Path.Combine(Path.GetTempPath(), $"graph_dl_{Guid.NewGuid():N}");
        await using var host = new GraphSession(hostId, hostRoom, dlDir);
        await host.StartAsync();
        Assert.True(host.ActualListenPort > 0);

        var receivedTcs = new TaskCompletionSource<ChatMessage>();
        host.MessageReceived += msg => receivedTcs.TrySetResult(msg);

        var guestRoom = new RoomInfo
        {
            RoomId = "direct-test",
            Name = "Direct Test",
            HostAddress = "127.0.0.1",
            HostPort = host.ActualListenPort,
            RoomKeyBase64 = key,
            Mode = RoomConnectionMode.DirectP2P,
            IsHost = false
        };

        await using var guest = new GraphSession(guestId, guestRoom, dlDir);
        await guest.StartAsync();

        await guest.SendChatMessageAsync(new ChatMessage { Text = "سلام گراف!" });

        var received = await receivedTcs.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal("سلام گراف!", received.Text);
        Assert.Equal("GuestUser", received.SenderName);

        try { Directory.Delete(dlDir, true); } catch { }
    }

    [Fact]
    public async Task BlindRelayServer_ForwardsEncryptedMessagesBetweenPeers()
    {
        await using var relay = new GraphRelayServer(0);
        relay.Start();
        Assert.True(relay.ActualPort > 0);

        var key = Convert.ToBase64String(GraphCrypto.GenerateRoomKey());
        var peerAId = GraphCrypto.GenerateIdentity("Alice");
        var peerBId = GraphCrypto.GenerateIdentity("Bob");
        var dlDir = Path.Combine(Path.GetTempPath(), $"graph_relay_dl_{Guid.NewGuid():N}");

        var roomA = new RoomInfo
        {
            RoomId = "relay-test",
            Name = "Relay Room",
            HostAddress = "127.0.0.1",
            HostPort = relay.ActualPort,
            RelayAddress = "127.0.0.1",
            RelayPort = relay.ActualPort,
            RoomKeyBase64 = key,
            Mode = RoomConnectionMode.Relay
        };

        var roomB = new RoomInfo
        {
            RoomId = "relay-test",
            Name = "Relay Room",
            HostAddress = "127.0.0.1",
            HostPort = relay.ActualPort,
            RelayAddress = "127.0.0.1",
            RelayPort = relay.ActualPort,
            RoomKeyBase64 = key,
            Mode = RoomConnectionMode.Relay
        };

        await using var peerA = new GraphSession(peerAId, roomA, dlDir);
        await using var peerB = new GraphSession(peerBId, roomB, dlDir);

        var receivedTcs = new TaskCompletionSource<ChatMessage>();
        peerB.MessageReceived += msg => receivedTcs.TrySetResult(msg);

        await peerA.StartAsync();
        await peerB.StartAsync();
        await Task.Delay(150);

        await peerA.SendChatMessageAsync(new ChatMessage { Text = "Relay E2EE Works" });

        var received = await receivedTcs.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal("Relay E2EE Works", received.Text);
        Assert.Equal("Alice", received.SenderName);

        try { Directory.Delete(dlDir, true); } catch { }
    }
}
