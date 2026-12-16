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

    [Fact]
    public async Task DirectHostAndClient_ExchangeEncryptedScreenFrames()
    {
        var key = Convert.ToBase64String(GraphCrypto.GenerateRoomKey());
        var hostId = GraphCrypto.GenerateIdentity("Presenter");
        var viewerId = GraphCrypto.GenerateIdentity("Viewer");
        var dlDir = Path.Combine(Path.GetTempPath(), $"graph_scr_{Guid.NewGuid():N}");

        var hostRoom = new RoomInfo
        {
            RoomId = "scr-test",
            Name = "Screen Room",
            HostAddress = "127.0.0.1",
            HostPort = 0,
            RoomKeyBase64 = key,
            Mode = RoomConnectionMode.LanDirect,
            IsHost = true
        };

        await using var host = new GraphSession(hostId, hostRoom, dlDir);
        await host.StartAsync();

        var guestRoom = new RoomInfo
        {
            RoomId = "scr-test",
            Name = "Screen Room",
            HostAddress = "127.0.0.1",
            HostPort = host.ActualListenPort,
            RoomKeyBase64 = key,
            Mode = RoomConnectionMode.DirectP2P,
            IsHost = false
        };

        await using var viewer = new GraphSession(viewerId, guestRoom, dlDir);
        var frameTcs = new TaskCompletionSource<(string Name, int W, int H, byte[] Bytes)>();
        viewer.ScreenFrameReceived += (_, name, w, h, stop, bytes) =>
        {
            if (!stop) frameTcs.TrySetResult((name, w, h, bytes));
        };

        await viewer.StartAsync();
        await Task.Delay(120);

        var fakeJpeg = new byte[] { 0xFF, 0xD8, 0xFF, 0xE0, 0x01, 0x02, 0xFF, 0xD9 };
        await host.SendScreenFrameAsync(1024, 576, fakeJpeg, isStop: false);

        var res = await frameTcs.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal("Presenter", res.Name);
        Assert.Equal(1024, res.W);
        Assert.Equal(576, res.H);
        Assert.Equal(fakeJpeg, res.Bytes);

        try { Directory.Delete(dlDir, true); } catch { }
    }

    [Fact]
    public async Task DirectHostAndClient_SyncLiveProfileUpdates()
    {
        var key = Convert.ToBase64String(GraphCrypto.GenerateRoomKey());
        var hostId = GraphCrypto.GenerateIdentity("HostA");
        var guestId = GraphCrypto.GenerateIdentity("OldName");
        var dlDir = Path.Combine(Path.GetTempPath(), $"graph_prof_{Guid.NewGuid():N}");

        var hostRoom = new RoomInfo
        {
            RoomId = "prof-test",
            Name = "Profile Room",
            HostAddress = "127.0.0.1",
            HostPort = 0,
            RoomKeyBase64 = key,
            Mode = RoomConnectionMode.LanDirect,
            IsHost = true
        };

        await using var host = new GraphSession(hostId, hostRoom, dlDir);
        await host.StartAsync();

        var guestRoom = new RoomInfo
        {
            RoomId = "prof-test",
            Name = "Profile Room",
            HostAddress = "127.0.0.1",
            HostPort = host.ActualListenPort,
            RoomKeyBase64 = key,
            Mode = RoomConnectionMode.DirectP2P,
            IsHost = false
        };

        await using var guest = new GraphSession(guestId, guestRoom, dlDir);
        var updatedTcs = new TaskCompletionSource<PeerState>();
        host.PeersChanged += peers =>
        {
            var g = peers.FirstOrDefault(p => p.PeerId == guestId.PeerId && p.DisplayName == "NewMatin");
            if (g is not null) updatedTcs.TrySetResult(g);
        };

        await guest.StartAsync();
        await Task.Delay(100);

        await guest.UpdateLocalProfileAsync("NewMatin", "Gaming", "#10b981", null);
        var updated = await updatedTcs.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal("NewMatin", updated.DisplayName);
        Assert.Equal("Gaming", updated.Bio);
        Assert.Equal("#10b981", updated.AvatarColor);

        try { Directory.Delete(dlDir, true); } catch { }
    }
}
