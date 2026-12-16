using System.Security.Cryptography;
using System.Text;
using Graph.Core.Models;

namespace Graph.Core.Crypto;

/// <summary>
/// Provides local identity key generation, HKDF domain-separated key derivation,
/// authenticated encryption (ChaCha20-Poly1305 with AES-256-GCM fallback), and invite link parsing.
/// </summary>
public static class GraphCrypto
{
    public const int KeySizeBytes = 32;
    public const int NonceSizeBytes = 12;
    public const int TagSizeBytes = 16;

    public static PeerIdentity GenerateIdentity(string displayName)
    {
        using var ecdsa = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var pubBytes = ecdsa.ExportSubjectPublicKeyInfo();
        var privBytes = ecdsa.ExportPkcs8PrivateKey();
        var peerId = DerivePeerId(pubBytes);

        return new PeerIdentity(
            PeerId: peerId,
            DisplayName: string.IsNullOrWhiteSpace(displayName) ? "User" : displayName.Trim(),
            PublicKeyBase64: Convert.ToBase64String(pubBytes),
            PrivateKeyPkcs8Base64: Convert.ToBase64String(privBytes));
    }

    public static string DerivePeerId(ReadOnlySpan<byte> publicKeyBytes)
    {
        Span<byte> hash = stackalloc byte[32];
        SHA256.HashData(publicKeyBytes, hash);
        var hex = Convert.ToHexString(hash[..4]);
        return $"GR-{hex[..4]}-{hex[4..8]}";
    }

    public static byte[] GenerateRoomKey()
    {
        return RandomNumberGenerator.GetBytes(KeySizeBytes);
    }

    public static byte[] DeriveSubKey(ReadOnlySpan<byte> roomKey, string purpose)
    {
        if (roomKey.Length != KeySizeBytes)
            throw new ArgumentException("Room key must be 32 bytes.", nameof(roomKey));

        var info = Encoding.UTF8.GetBytes($"graph-v1:{purpose}");
        var output = new byte[KeySizeBytes];
        HKDF.DeriveKey(HashAlgorithmName.SHA256, roomKey, output, salt: default, info: info);
        return output;
    }

    public static string DeriveRelayRoutingToken(ReadOnlySpan<byte> roomKey)
    {
        var routeKey = DeriveSubKey(roomKey, "relay-routing-token");
        Span<byte> hash = stackalloc byte[32];
        SHA256.HashData(routeKey, hash);
        return Base64UrlEncode(hash[..16]);
    }

    public static byte[] EncryptAead(ReadOnlySpan<byte> key, ReadOnlySpan<byte> plaintext, ReadOnlySpan<byte> associatedData = default)
    {
        if (key.Length != KeySizeBytes)
            throw new ArgumentException("Encryption key must be 32 bytes.", nameof(key));

        var output = new byte[NonceSizeBytes + plaintext.Length + TagSizeBytes];
        var nonce = output.AsSpan(0, NonceSizeBytes);
        RandomNumberGenerator.Fill(nonce);

        var ciphertext = output.AsSpan(NonceSizeBytes, plaintext.Length);
        var tag = output.AsSpan(NonceSizeBytes + plaintext.Length, TagSizeBytes);

        if (ChaCha20Poly1305.IsSupported)
        {
            using var cipher = new ChaCha20Poly1305(key);
            cipher.Encrypt(nonce, plaintext, ciphertext, tag, associatedData);
        }
        else
        {
            using var cipher = new AesGcm(key, TagSizeBytes);
            cipher.Encrypt(nonce, plaintext, ciphertext, tag, associatedData);
        }

        return output;
    }

    public static byte[] DecryptAead(ReadOnlySpan<byte> key, ReadOnlySpan<byte> sealedPayload, ReadOnlySpan<byte> associatedData = default)
    {
        if (key.Length != KeySizeBytes)
            throw new ArgumentException("Encryption key must be 32 bytes.", nameof(key));

        if (sealedPayload.Length < NonceSizeBytes + TagSizeBytes)
            throw new CryptographicException("Encrypted payload is truncated.");

        var nonce = sealedPayload[..NonceSizeBytes];
        var cipherLen = sealedPayload.Length - NonceSizeBytes - TagSizeBytes;
        var ciphertext = sealedPayload.Slice(NonceSizeBytes, cipherLen);
        var tag = sealedPayload.Slice(NonceSizeBytes + cipherLen, TagSizeBytes);
        var plaintext = new byte[cipherLen];

        if (ChaCha20Poly1305.IsSupported)
        {
            using var cipher = new ChaCha20Poly1305(key);
            cipher.Decrypt(nonce, ciphertext, tag, plaintext, associatedData);
        }
        else
        {
            using var cipher = new AesGcm(key, TagSizeBytes);
            cipher.Decrypt(nonce, ciphertext, tag, plaintext, associatedData);
        }

        return plaintext;
    }

    public static string ComputeSha256Hex(ReadOnlySpan<byte> data)
    {
        Span<byte> hash = stackalloc byte[32];
        SHA256.HashData(data, hash);
        return Convert.ToHexString(hash).ToLowerInvariant();
    }

    public static string CreateInviteLink(RoomInfo room)
    {
        var keyBytes = Convert.FromBase64String(room.RoomKeyBase64);
        var keyUrl = Base64UrlEncode(keyBytes);
        var encodedName = Uri.EscapeDataString(room.Name);

        if (room.Mode == RoomConnectionMode.Relay && !string.IsNullOrWhiteSpace(room.RelayAddress))
        {
            var token = DeriveRelayRoutingToken(keyBytes);
            return $"graph://relay/{room.RelayAddress}:{room.RelayPort}/{token}?n={encodedName}#{keyUrl}";
        }

        return $"graph://join/{room.HostAddress}:{room.HostPort}?n={encodedName}#{keyUrl}";
    }

    public static bool TryParseInviteLink(string input, out InviteTarget? target)
    {
        target = null;
        if (string.IsNullOrWhiteSpace(input))
            return false;

        var trimmed = input.Trim();
        if (!trimmed.Contains("://", StringComparison.Ordinal))
        {
            // Support short form: 192.168.1.10:47200#base64urlKey
            trimmed = $"graph://join/{trimmed}";
        }

        if (!Uri.TryCreate(trimmed, UriKind.Absolute, out var uri) ||
            !string.Equals(uri.Scheme, "graph", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var fragment = uri.Fragment.TrimStart('#');
        if (string.IsNullOrWhiteSpace(fragment))
            return false;

        byte[] keyBytes;
        try
        {
            keyBytes = Base64UrlDecode(fragment);
            if (keyBytes.Length != KeySizeBytes)
                return false;
        }
        catch
        {
            return false;
        }

        var roomName = "Graph Room";
        if (!string.IsNullOrEmpty(uri.Query))
        {
            foreach (var part in uri.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
            {
                var kv = part.Split('=', 2);
                if (kv.Length == 2 && kv[0] == "n")
                    roomName = Uri.UnescapeDataString(kv[1]);
            }
        }

        var host = uri.Host;
        if (string.IsNullOrWhiteSpace(host))
            return false;

        if (string.Equals(uri.AbsolutePath.Trim('/'), "", StringComparison.Ordinal) &&
            string.Equals(uri.Authority, uri.Authority, StringComparison.Ordinal))
        {
            // Normal join URL: graph://join/host:port?...#key -> Host is "join", path has host:port!
        }

        if (string.Equals(host, "join", StringComparison.OrdinalIgnoreCase))
        {
            var endpoint = uri.AbsolutePath.Trim('/');
            if (!TryParseHostPort(endpoint, 47200, out var targetHost, out var targetPort))
                return false;

            target = new InviteTarget(
                Mode: RoomConnectionMode.DirectP2P,
                Host: targetHost,
                Port: targetPort,
                RoomKeyBase64: Convert.ToBase64String(keyBytes),
                RoomName: roomName,
                RelayRoutingToken: null);
            return true;
        }

        if (string.Equals(host, "relay", StringComparison.OrdinalIgnoreCase))
        {
            var segments = uri.AbsolutePath.Trim('/').Split('/', StringSplitOptions.RemoveEmptyEntries);
            if (segments.Length < 1 || !TryParseHostPort(segments[0], 47210, out var relayHost, out var relayPort))
                return false;

            var token = segments.Length >= 2 ? segments[1] : DeriveRelayRoutingToken(keyBytes);
            target = new InviteTarget(
                Mode: RoomConnectionMode.Relay,
                Host: relayHost,
                Port: relayPort,
                RoomKeyBase64: Convert.ToBase64String(keyBytes),
                RoomName: roomName,
                RelayRoutingToken: token);
            return true;
        }

        return false;
    }

    public static bool TryParseHostPort(string endpoint, int defaultPort, out string host, out int port)
    {
        host = "";
        port = defaultPort;
        if (string.IsNullOrWhiteSpace(endpoint))
            return false;

        var idx = endpoint.LastIndexOf(':');
        if (idx > 0 && idx < endpoint.Length - 1 && !endpoint[idx..].Contains(']'))
        {
            host = endpoint[..idx].Trim('[', ']');
            return int.TryParse(endpoint[(idx + 1)..], out port) && port is > 0 and <= 65535;
        }

        host = endpoint.Trim('[', ']');
        return !string.IsNullOrWhiteSpace(host);
    }

    public static string Base64UrlEncode(ReadOnlySpan<byte> data)
    {
        return Convert.ToBase64String(data).TrimEnd('=').Replace('+', '-').Replace('/', '_');
    }

    public static byte[] Base64UrlDecode(string input)
    {
        var padded = input.Replace('-', '+').Replace('_', '/');
        switch (padded.Length % 4)
        {
            case 2: padded += "=="; break;
            case 3: padded += "="; break;
        }
        return Convert.FromBase64String(padded);
    }
}

public sealed record InviteTarget(
    RoomConnectionMode Mode,
    string Host,
    int Port,
    string RoomKeyBase64,
    string RoomName,
    string? RelayRoutingToken);
