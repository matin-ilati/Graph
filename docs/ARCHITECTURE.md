# Graph Architecture

## 1. Network Topologies

Graph supports three connection topologies without any external cloud dependency:

1. **LAN Direct (`RoomConnectionMode.LanDirect`)**
   - Host binds TCP (`HostPort`, default `47200`) for reliable encrypted control/chat/file frames and UDP on the same port for low-latency encrypted voice frames.
   - `LanDiscoveryService` broadcasts a compact JSON beacon (`<150 bytes`) on UDP port `47201` (broadcast + multicast `239.255.47.42`) every 2 seconds so peers on the same subnet discover rooms automatically.
2. **Direct P2P (`RoomConnectionMode.DirectP2P`)**
   - Peers connect directly via `graph://join/<ip>:<port>?n=<name>#<base64urlKey>` across LAN, virtual LAN (WireGuard/ZeroTier/Radmin), or port-forwarded domestic IPv4/IPv6.
3. **Blind Relay (`RoomConnectionMode.Relay`)**
   - Used when both peers are behind symmetric/CGNAT routers on domestic networks.
   - Peers derive a 16-byte `RelayRoutingToken = Base64Url(SHA256(HKDF(roomKey, "graph-v1:relay-routing-token"))[..16])`.
   - `Graph.Relay` only sees `RelayRoutingToken` and blindly forwards already-encrypted AEAD frames between registered sockets in that bucket.

## 2. Binary Voice Packet Layout (UDP)

Every 20 ms voice frame (only transmitted when VAD/PTT permits) uses a 22-byte authenticated header + AEAD payload:

| Offset | Size | Field | Authenticated (AAD) |
| :--- | :--- | :--- | :--- |
| 0 | 1 | Magic (`0x47`) | Yes |
| 1 | 8 | `SenderTag` (`SHA256(peerId)[..8]`) | Yes |
| 9 | 4 | Sequence (`uint32` BE) | Yes |
| 13 | 8 | Timestamp (`int64` BE ms) | Yes |
| 21 | 1 | Flags (`1` = speaking) | Yes |
| 22 | 12 | Random Nonce | — |
| 34 | N | Encrypted Opus Frame | — |
| 34+N | 16 | AEAD Auth Tag | — |

## 3. Audio & Screen Share Pipeline

- **Capture**: 16 kHz, 16-bit mono, 20 ms frame (`320` samples).
- **Pre-processing**: Optional 80 Hz 1st-order high-pass filter + adaptive RMS VAD with 240 ms hangover.
- **Codec**: Concentus pure-managed Opus (`OPUS_APPLICATION_VOIP`, VBR + DTX + Inband FEC), selectable at `12`, `20`, or `32 kbps`.
- **Playback**: Per-peer `OpusDecoder` + `BufferedWaveProvider` + `VolumeSampleProvider` mixed via NAudio `MixingSampleProvider`.
- **Screen Sharing**: Captures primary display via GDI `BitBlt`, scales down to `1024 px` max width, encodes as compact JPEG (`quality 55`), and skips unchanged frames via SHA-256 hash comparison so static screens use `0 kbps`. Frames are AEAD-encrypted inside `ControlPacketType.ScreenFrame`.
- **Auto UPnP IGD**: Queries only private/local router SSDP (`239.255.255.250:1900`) to map TCP+UDP `HostPort` and discover the router's WAN IP on domestic networks without contacting any external server.
