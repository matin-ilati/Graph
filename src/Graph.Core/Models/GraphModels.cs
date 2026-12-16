namespace Graph.Core.Models;

public enum RoomConnectionMode
{
    LanDirect = 0,
    DirectP2P = 1,
    Relay = 2
}

public enum ChatMessageKind
{
    Text = 0,
    VoiceNote = 1,
    File = 2,
    System = 3
}

public enum BandwidthProfile
{
    UltraLow12 = 12000,
    Balanced20 = 20000,
    Crisp32 = 32000
}

public sealed record PeerIdentity(
    string PeerId,
    string DisplayName,
    string PublicKeyBase64,
    string PrivateKeyPkcs8Base64 = "");

public sealed class RoomInfo
{
    public string RoomId { get; set; } = "";
    public string Name { get; set; } = "";
    public string HostAddress { get; set; } = "127.0.0.1";
    public int HostPort { get; set; } = 47200;
    public string? RelayAddress { get; set; }
    public int RelayPort { get; set; } = 47210;
    public string RoomKeyBase64 { get; set; } = "";
    public RoomConnectionMode Mode { get; set; } = RoomConnectionMode.LanDirect;
    public bool IsHost { get; set; }
    public DateTimeOffset CreatedAtUtc { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset LastActivityUtc { get; set; } = DateTimeOffset.UtcNow;
    public string LastMessagePreview { get; set; } = "";
    public int UnreadCount { get; set; }
    public int MemberCount { get; set; } = 1;
    public int VoiceMemberCount { get; set; }
}

public sealed class PeerState
{
    public string PeerId { get; set; } = "";
    public string DisplayName { get; set; } = "";
    public string Bio { get; set; } = "";
    public string AvatarColor { get; set; } = "#3b82f6";
    public string? AvatarDataUrl { get; set; }
    public bool IsOnline { get; set; } = true;
    public bool InVoice { get; set; }
    public bool IsMuted { get; set; }
    public bool IsDeafened { get; set; }
    public bool IsSpeaking { get; set; }
    public bool IsScreenSharing { get; set; }
    public float AudioLevel { get; set; }
    public int PingMs { get; set; }
    public float Volume { get; set; } = 1.0f;
}

public sealed class ChatMessage
{
    public string MessageId { get; set; } = Guid.NewGuid().ToString("N");
    public string RoomId { get; set; } = "";
    public string SenderId { get; set; } = "";
    public string SenderName { get; set; } = "";
    public ChatMessageKind Kind { get; set; } = ChatMessageKind.Text;
    public string Text { get; set; } = "";
    public string? ReplyToId { get; set; }
    public string? ReplyToPreview { get; set; }
    public string? AttachmentName { get; set; }
    public long AttachmentSize { get; set; }
    public string? AttachmentSha256 { get; set; }
    public string? AttachmentLocalPath { get; set; }
    public int VoiceNoteDurationMs { get; set; }
    public byte[]? VoiceNoteOpusPayload { get; set; }
    public float[]? VoiceWaveform { get; set; }
    public DateTimeOffset TimestampUtc { get; set; } = DateTimeOffset.UtcNow;
    public bool IsOutgoing { get; set; }
}

public sealed class DiscoveredRoom
{
    public string RoomId { get; set; } = "";
    public string Name { get; set; } = "";
    public string HostName { get; set; } = "";
    public string HostIp { get; set; } = "";
    public int Port { get; set; }
    public int MemberCount { get; set; }
    public int VoiceCount { get; set; }
    public bool RequiresInviteKey { get; set; } = true;
    public DateTimeOffset LastSeenUtc { get; set; } = DateTimeOffset.UtcNow;
}

public sealed class NetworkTelemetry
{
    public int PingMs { get; set; }
    public double UploadKbps { get; set; }
    public double DownloadKbps { get; set; }
    public long TotalBytesSent { get; set; }
    public long TotalBytesReceived { get; set; }
    public RoomConnectionMode Mode { get; set; }
    public int ActiveVoicePeers { get; set; }
    public bool IsConnected { get; set; }
}

public sealed class AppSettings
{
    public string DisplayName { get; set; } = Environment.UserName;
    public string Bio { get; set; } = "Available on Graph";
    public string AvatarColor { get; set; } = "#3b82f6";
    public string? AvatarDataUrl { get; set; }
    public string Language { get; set; } = "en";
    public string Theme { get; set; } = "dark";
    public BandwidthProfile BandwidthProfile { get; set; } = BandwidthProfile.Balanced20;
    public int MicDeviceNumber { get; set; } = -1;
    public int SpeakerDeviceNumber { get; set; } = -1;
    public bool VadEnabled { get; set; } = true;
    public float VadThreshold { get; set; } = 0.015f;
    public bool NoiseGateEnabled { get; set; } = true;
    public bool PushToTalkEnabled { get; set; }
    public string PushToTalkKey { get; set; } = "V";
    public float InputGain { get; set; } = 1.0f;
    public int DefaultListenPort { get; set; } = 47200;
    public string DefaultRelayEndpoint { get; set; } = "";
    public int ScreenShareFps { get; set; } = 5;
    public int ScreenShareQuality { get; set; } = 55;
    public bool AutoUpnpEnabled { get; set; } = true;
}
