using System.Security.Cryptography;
using System.Text;
using Graph.Core.Crypto;
using Graph.Core.Models;
using Graph.Core.Protocol;
using Graph.Core.Storage;
using Xunit;

namespace Graph.Tests;

public class CryptoAndProtocolTests
{
    [Fact]
    public void IdentityGeneration_CreatesDeterministicPeerId()
    {
        var id = GraphCrypto.GenerateIdentity("Matin");
        Assert.StartsWith("GR-", id.PeerId);
        Assert.Equal("Matin", id.DisplayName);
        Assert.NotEmpty(id.PublicKeyBase64);
        Assert.NotEmpty(id.PrivateKeyPkcs8Base64);
    }

    [Fact]
    public void AeadEncryptDecrypt_RoundTripsAndDetectsTamper()
    {
        var roomKey = GraphCrypto.GenerateRoomKey();
        var chatKey = GraphCrypto.DeriveSubKey(roomKey, "chat-control-v1");
        var voiceKey = GraphCrypto.DeriveSubKey(roomKey, "voice-media-v1");
        Assert.NotEqual(chatKey, voiceKey);

        var plaintext = Encoding.UTF8.GetBytes("سلام دوستان! تست پیام امن گراف");
        var sealedBytes = GraphCrypto.EncryptAead(chatKey, plaintext, "aad-1"u8);

        var decrypted = GraphCrypto.DecryptAead(chatKey, sealedBytes, "aad-1"u8);
        Assert.Equal(plaintext, decrypted);

        // Tampering a ciphertext byte must fail authentication
        sealedBytes[^1] ^= 0xFF;
        Assert.ThrowsAny<CryptographicException>(() => GraphCrypto.DecryptAead(chatKey, sealedBytes, "aad-1"u8));
    }

    [Fact]
    public void InviteLinks_RoundTrip_ForDirectAndRelay()
    {
        var key = Convert.ToBase64String(GraphCrypto.GenerateRoomKey());

        var lanRoom = new RoomInfo
        {
            RoomId = "r1",
            Name = "تیم گیم",
            HostAddress = "192.168.1.44",
            HostPort = 47200,
            RoomKeyBase64 = key,
            Mode = RoomConnectionMode.LanDirect
        };

        var lanInvite = GraphCrypto.CreateInviteLink(lanRoom);
        Assert.True(GraphCrypto.TryParseInviteLink(lanInvite, out var parsedLan));
        Assert.NotNull(parsedLan);
        Assert.Equal("192.168.1.44", parsedLan.Host);
        Assert.Equal(47200, parsedLan.Port);
        Assert.Equal("تیم گیم", parsedLan.RoomName);
        Assert.Equal(key, parsedLan.RoomKeyBase64);

        var relayRoom = new RoomInfo
        {
            RoomId = "r2",
            Name = "Squad",
            RelayAddress = "185.10.20.30",
            RelayPort = 47210,
            RoomKeyBase64 = key,
            Mode = RoomConnectionMode.Relay
        };

        var relayInvite = GraphCrypto.CreateInviteLink(relayRoom);
        Assert.True(GraphCrypto.TryParseInviteLink(relayInvite, out var parsedRelay));
        Assert.NotNull(parsedRelay);
        Assert.Equal(RoomConnectionMode.Relay, parsedRelay.Mode);
        Assert.Equal("185.10.20.30", parsedRelay.Host);
        Assert.Equal(47210, parsedRelay.Port);
        Assert.Equal(key, parsedRelay.RoomKeyBase64);
    }

    [Fact]
    public void VoiceUdpPacket_EncryptsAndAuthenticatesHeader()
    {
        var voiceKey = GraphCrypto.DeriveSubKey(GraphCrypto.GenerateRoomKey(), "voice-media-v1");
        var frame = new byte[] { 0x11, 0x22, 0x33, 0x44, 0x55 };
        var original = new VoiceUdpPacket(SenderTag: 987654321UL, Sequence: 42, TimestampMs: 123456789L, IsSpeaking: true, OpusFrame: frame);

        var datagram = PacketCodec.EncodeVoiceUdpPacket(voiceKey, original);
        Assert.True(PacketCodec.TryDecodeVoiceUdpPacket(voiceKey, datagram, out var decoded));
        Assert.NotNull(decoded);
        Assert.Equal(original.SenderTag, decoded.SenderTag);
        Assert.Equal(original.Sequence, decoded.Sequence);
        Assert.True(decoded.IsSpeaking);
        Assert.Equal(frame, decoded.OpusFrame);

        // Tamper speaking flag in authenticated AAD header -> must fail
        datagram[21] = 0;
        Assert.False(PacketCodec.TryDecodeVoiceUdpPacket(voiceKey, datagram, out _));
    }

    [Fact]
    public async Task LocalStore_PersistsRoomsAndMessages()
    {
        var dbPath = Path.Combine(Path.GetTempPath(), $"graph_test_{Guid.NewGuid():N}.db");
        try
        {
            using var store = new LocalStore(dbPath);
            var id = await store.GetOrCreateIdentityAsync("Tester");
            Assert.Equal("Tester", id.DisplayName);

            var room = new RoomInfo
            {
                RoomId = "room-1",
                Name = "Test Room",
                RoomKeyBase64 = Convert.ToBase64String(GraphCrypto.GenerateRoomKey())
            };
            await store.UpsertRoomAsync(room);

            await store.SaveMessageAsync(new ChatMessage
            {
                RoomId = "room-1",
                SenderId = id.PeerId,
                SenderName = id.DisplayName,
                Kind = ChatMessageKind.Text,
                Text = "Hello SQLite",
                IsOutgoing = true
            });

            var rooms = await store.GetRoomsAsync();
            var msgs = await store.GetMessagesAsync("room-1");
            Assert.Single(rooms);
            Assert.Single(msgs);
            Assert.Equal("Hello SQLite", msgs[0].Text);
        }
        finally
        {
            try { File.Delete(dbPath); } catch { }
        }
    }
}
