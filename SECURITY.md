# Security Policy

## Cryptographic Design

- **Identity Keys**: Generated locally per installation using ECDSA P-256 (`System.Security.Cryptography.ECDsa`). Peer IDs are derived from the SHA-256 fingerprint of the public key (`GR-XXXX-XXXX`).
- **Room Encryption**: Each room uses a 256-bit cryptographically random secret (`RandomNumberGenerator.GetBytes(32)`), distributed strictly via the invite link fragment (`#key`), which is never sent to relay nodes.
- **Key Separation**: Domain-separated subkeys are derived using `HKDF-SHA256`:
  - `graph-v1:chat-control-v1` — TCP control, chat messages, voice notes, and P2P file transfers
  - `graph-v1:voice-media-v1` — UDP Opus voice frames
  - `graph-v1:relay-routing-token` — Blind room routing identifier for `Graph.Relay`
- **AEAD Cipher**: `ChaCha20-Poly1305` (with `AES-256-GCM` fallback if unsupported by the host OS) using fresh 96-bit random nonces per message/packet and 128-bit authentication tags.
- **File Integrity**: P2P file transfers include a full-file SHA-256 digest verified before writing received files to disk.

## Local Privacy

- Zero telemetry, zero analytics, zero external font/CDN requests.
- All messages and room metadata are stored locally on the user's device in SQLite (`%LocalAppData%\Graph\graph_local.db`).

## Reporting a Vulnerability

Please open a private security advisory on GitHub or report issues without exposing live room keys.
