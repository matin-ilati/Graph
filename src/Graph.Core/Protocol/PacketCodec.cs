using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Graph.Core.Crypto;
using Graph.Core.Models;

namespace Graph.Core.Protocol;

public enum ControlPacketType : byte
{
    Hello = 1,
    RoomState = 2,
    ChatMessage = 3,
    FileOffer = 4,
    FileChunk = 5,
    VoiceControl = 6,
    Ping = 7,
    Pong = 8,
    ScreenFrame = 9,
    ProfileUpdate = 10,
    RelayRegister = 20,
    RelayForward = 21
}

public sealed record ControlEnvelope(
    ControlPacketType Type,
    string SenderId,
    long TimestampMs,
    byte[] Payload);

public sealed record HelloPayload(
    string PeerId,
    string DisplayName,
    string PublicKeyBase64,
    int UdpListenPort,
    string Bio = "",
    string AvatarColor = "#3b82f6",
    string? AvatarDataUrl = null);

public sealed record ProfileUpdatePayload(
    string DisplayName,
    string Bio,
    string AvatarColor,
    string? AvatarDataUrl);

public sealed record RoomStatePayload(
    string RoomId,
    string RoomName,
    List<PeerState> Peers);

public sealed record VoiceControlPayload(
    bool InVoice,
    bool IsMuted,
    bool IsDeafened,
    int UdpPort,
    bool IsScreenSharing = false);

public sealed record ScreenFramePayload(
    int Width,
    int Height,
    bool IsStop,
    byte[] JpegBytes);

public sealed record FileOfferPayload(
    string TransferId,
    string MessageId,
    string FileName,
    long FileSize,
    string Sha256Hex,
    int TotalChunks);

public sealed record FileChunkPayload(
    string TransferId,
    int ChunkIndex,
    byte[] Data);

public sealed record VoiceUdpPacket(
    ulong SenderTag,
    uint Sequence,
    long TimestampMs,
    bool IsSpeaking,
    byte[] OpusFrame);

public sealed record LanBeaconPacket(
    string RoomId,
    string RoomName,
    string HostName,
    int TcpPort,
    int MemberCount,
    int VoiceCount);

/// <summary>
/// Compact binary framing and AEAD packet encryption for Graph control, file, and voice channels.
/// </summary>
public static class PacketCodec
{
    private const byte VoiceMagic = 0x47; // 'G'
    private const byte BeaconMagic = 0x42; // 'B'
    public const int MaxControlFrameBytes = 2 * 1024 * 1024; // 2 MB cap

    public static async Task WriteEncryptedControlAsync(
        Stream stream,
        ReadOnlyMemory<byte> chatKey,
        ControlEnvelope envelope,
        CancellationToken ct = default)
    {
        var plain = SerializeControlEnvelope(envelope);
        var encrypted = GraphCrypto.EncryptAead(chatKey.Span, plain);

        var header = new byte[4];
        BinaryPrimitives.WriteInt32BigEndian(header, encrypted.Length);
        await stream.WriteAsync(header, ct);
        await stream.WriteAsync(encrypted, ct);
        await stream.FlushAsync(ct);
    }

    public static async Task<ControlEnvelope?> ReadEncryptedControlAsync(
        Stream stream,
        ReadOnlyMemory<byte> chatKey,
        CancellationToken ct = default)
    {
        var header = new byte[4];
        if (!await ReadExactAsync(stream, header, ct))
            return null;

        var len = BinaryPrimitives.ReadInt32BigEndian(header);
        if (len <= 0 || len > MaxControlFrameBytes)
            throw new InvalidDataException($"Invalid control frame length: {len}");

        var encrypted = new byte[len];
        if (!await ReadExactAsync(stream, encrypted, ct))
            return null;

        var plain = GraphCrypto.DecryptAead(chatKey.Span, encrypted);
        return DeserializeControlEnvelope(plain);
    }

    public static async Task WritePlainFrameAsync(Stream stream, byte type, byte[] payload, CancellationToken ct = default)
    {
        var frame = new byte[5 + payload.Length];
        BinaryPrimitives.WriteInt32BigEndian(frame.AsSpan(0, 4), 1 + payload.Length);
        frame[4] = type;
        payload.CopyTo(frame.AsSpan(5));
        await stream.WriteAsync(frame, ct);
        await stream.FlushAsync(ct);
    }

    public static async Task<(byte Type, byte[] Payload)?> ReadPlainFrameAsync(Stream stream, CancellationToken ct = default)
    {
        var header = new byte[4];
        if (!await ReadExactAsync(stream, header, ct))
            return null;

        var len = BinaryPrimitives.ReadInt32BigEndian(header);
        if (len < 1 || len > MaxControlFrameBytes)
            throw new InvalidDataException($"Invalid relay frame length: {len}");

        var body = new byte[len];
        if (!await ReadExactAsync(stream, body, ct))
            return null;

        return (body[0], body[1..]);
    }

    public static byte[] SerializeControlEnvelope(ControlEnvelope env)
    {
        var senderBytes = Encoding.UTF8.GetBytes(env.SenderId);
        var buf = new byte[1 + 2 + senderBytes.Length + 8 + 4 + env.Payload.Length];
        var span = buf.AsSpan();
        var pos = 0;

        span[pos++] = (byte)env.Type;
        BinaryPrimitives.WriteUInt16BigEndian(span.Slice(pos, 2), (ushort)senderBytes.Length);
        pos += 2;
        senderBytes.CopyTo(span.Slice(pos));
        pos += senderBytes.Length;
        BinaryPrimitives.WriteInt64BigEndian(span.Slice(pos, 8), env.TimestampMs);
        pos += 8;
        BinaryPrimitives.WriteInt32BigEndian(span.Slice(pos, 4), env.Payload.Length);
        pos += 4;
        env.Payload.CopyTo(span.Slice(pos));
        return buf;
    }

    public static ControlEnvelope DeserializeControlEnvelope(ReadOnlySpan<byte> data)
    {
        var pos = 0;
        var type = (ControlPacketType)data[pos++];
        var senderLen = BinaryPrimitives.ReadUInt16BigEndian(data.Slice(pos, 2));
        pos += 2;
        var senderId = Encoding.UTF8.GetString(data.Slice(pos, senderLen));
        pos += senderLen;
        var ts = BinaryPrimitives.ReadInt64BigEndian(data.Slice(pos, 8));
        pos += 8;
        var payloadLen = BinaryPrimitives.ReadInt32BigEndian(data.Slice(pos, 4));
        pos += 4;
        var payload = data.Slice(pos, payloadLen).ToArray();
        return new ControlEnvelope(type, senderId, ts, payload);
    }

    public static ulong ComputeSenderTag(string peerId)
    {
        Span<byte> hash = stackalloc byte[32];
        SHA256.HashData(Encoding.UTF8.GetBytes(peerId), hash);
        return BinaryPrimitives.ReadUInt64BigEndian(hash[..8]);
    }

    public static byte[] EncodeVoiceUdpPacket(ReadOnlySpan<byte> voiceKey, VoiceUdpPacket packet)
    {
        // Header (22 bytes, authenticated as AAD): [1B magic][8B senderTag][4B seq][8B ts][1B flags]
        var aad = new byte[22];
        var span = aad.AsSpan();
        span[0] = VoiceMagic;
        BinaryPrimitives.WriteUInt64BigEndian(span.Slice(1, 8), packet.SenderTag);
        BinaryPrimitives.WriteUInt32BigEndian(span.Slice(9, 4), packet.Sequence);
        BinaryPrimitives.WriteInt64BigEndian(span.Slice(13, 8), packet.TimestampMs);
        span[21] = packet.IsSpeaking ? (byte)1 : (byte)0;

        var sealedAudio = GraphCrypto.EncryptAead(voiceKey, packet.OpusFrame, aad);
        var full = new byte[aad.Length + sealedAudio.Length];
        aad.CopyTo(full, 0);
        sealedAudio.CopyTo(full, aad.Length);
        return full;
    }

    public static bool TryDecodeVoiceUdpPacket(ReadOnlySpan<byte> voiceKey, ReadOnlySpan<byte> datagram, out VoiceUdpPacket? packet)
    {
        packet = null;
        if (datagram.Length < 22 + GraphCrypto.NonceSizeBytes + GraphCrypto.TagSizeBytes)
            return false;
        if (datagram[0] != VoiceMagic)
            return false;

        var aad = datagram[..22];
        var senderTag = BinaryPrimitives.ReadUInt64BigEndian(aad.Slice(1, 8));
        var seq = BinaryPrimitives.ReadUInt32BigEndian(aad.Slice(9, 4));
        var ts = BinaryPrimitives.ReadInt64BigEndian(aad.Slice(13, 8));
        var speaking = aad[21] == 1;

        try
        {
            var opusFrame = GraphCrypto.DecryptAead(voiceKey, datagram[22..], aad);
            packet = new VoiceUdpPacket(senderTag, seq, ts, speaking, opusFrame);
            return true;
        }
        catch
        {
            return false;
        }
    }

    public static byte[] EncodeLanBeacon(LanBeaconPacket beacon)
    {
        var json = JsonSerializer.SerializeToUtf8Bytes(beacon);
        var buf = new byte[1 + json.Length];
        buf[0] = BeaconMagic;
        json.CopyTo(buf, 1);
        return buf;
    }

    public static bool TryDecodeLanBeacon(ReadOnlySpan<byte> data, out LanBeaconPacket? beacon)
    {
        beacon = null;
        if (data.Length < 4 || data[0] != BeaconMagic)
            return false;

        try
        {
            beacon = JsonSerializer.Deserialize<LanBeaconPacket>(data[1..]);
            return beacon is not null;
        }
        catch
        {
            return false;
        }
    }

    public static byte[] SerializeJson<T>(T value) => JsonSerializer.SerializeToUtf8Bytes(value);
    public static T? DeserializeJson<T>(ReadOnlySpan<byte> data) => JsonSerializer.Deserialize<T>(data);

    private static async Task<bool> ReadExactAsync(Stream stream, Memory<byte> buffer, CancellationToken ct)
    {
        var total = 0;
        while (total < buffer.Length)
        {
            var read = await stream.ReadAsync(buffer[total..], ct);
            if (read == 0)
                return false;
            total += read;
        }
        return true;
    }
}
