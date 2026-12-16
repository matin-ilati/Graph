# Graph (گراف)

**A lightweight, local-first, end-to-end encrypted Windows messenger & voice room app designed to work over LAN and domestic networks without requiring international internet.**

پیام‌رسان و ویس‌روم سبک، امن و محلی برای ویندوز با رابط کاربری مینیمال و الهام‌گرفته از تلگرام — طراحی‌شده برای کارکرد بدون نیاز به اینترنت بین‌الملل، با کمترین مصرف رم، پردازنده و پهنای باند.

---

## Key Features / ویژگی‌های کلیدی

- **No International Internet Required / بدون نیاز به اینترنت بین‌الملل**
  - **LAN Auto-Discovery (UDP Broadcast/Multicast)**: Friends on the same Wi-Fi, LAN, or virtual LAN (WireGuard / Radmin / ZeroTier) discover open rooms automatically.
  - **Direct Invite Links (`graph://join/IP:Port?n=...#Key`)**: Join a friend's hosted room directly with a single invite link — no phone number, no email, no external account.
  - **Optional Blind Relay (`Graph.Relay`)**: Ultra-lightweight single-binary relay node for strict NAT traversal on domestic networks. The relay only forwards encrypted frames and cannot read messages or voice.
- **Minimal Bandwidth Voice Rooms / ویس‌روم فوق‌کم‌مصرف**
  - Powered by **Opus (16 kHz VoIP)** with selectable bitrate profiles (`12 kbps`, `20 kbps`, `32 kbps`).
  - **Smart VAD + DTX + High-Pass Noise Gate**: Sends **0 voice packets during silence** and supports **Push-to-Talk**.
  - Live telemetry (`ms` ping & `kbps` usage), per-peer volume sliders, mute, deafen, and glowing speaking indicators.
- **Telegram-Inspired Minimal UI / رابط کاربری مدرن و مینیمال**
  - Familiar 3-column layout: Telegram-style chat/room list & drawer + clean message timeline (text, replies, Opus voice notes, SHA-256 verified P2P file sharing) + collapsible Voice Room menu.
  - Full **Persian (RTL)** & **English (LTR)** support with **Dark / Light** themes.
- **Lightweight Windows Native Host / سبک و کم‌مصرف روی سیستم**
  - Built on **.NET** + Windows built-in **WebView2** (no heavy Electron/Chromium bundle) + local **SQLite** storage.
  - Zero telemetry, zero external CDNs, 100% offline assets.
- **End-to-End Encrypted (E2EE) / امنیت سرتاسری**
  - Room keys are shared strictly out-of-band inside invite fragments (`#Key`) and never transmitted to relays.
  - Domain-separated **HKDF-SHA256** subkeys for chat (`ChaCha20-Poly1305` / `AES-256-GCM`) and encrypted UDP voice frames.

---

## Project Structure

```text
Graph/
├── src/
│   ├── Graph.Core/       # E2EE crypto, binary protocol, LAN discovery, P2P/Relay session, SQLite store
│   ├── Graph.Audio/      # NAudio WASAPI capture/mixer + Concentus Opus codec + VAD/DTX
│   ├── Graph.Relay/      # Standalone blind packet relay server for domestic/NAT networks
│   └── Graph.Desktop/    # Windows WPF + WebView2 minimal Telegram-style desktop app
├── tests/
│   └── Graph.Tests/      # Unit & integration tests (crypto, Opus/VAD, direct P2P, blind relay)
├── docs/
│   └── ARCHITECTURE.md   # Protocol & network architecture details
├── .github/workflows/
│   └── release.yml       # Automated CI build, test, and Windows release packaging
├── SECURITY.md
└── LICENSE
```

---

## Quick Start (Build & Run)

### Prerequisites
- Windows 10 / 11 (with Microsoft Edge WebView2 Runtime — preinstalled on Windows 11)
- .NET SDK (10.0+)

### Build & Run Desktop App
```powershell
dotnet restore Graph.sln
dotnet test tests/Graph.Tests/Graph.Tests.csproj
dotnet run --project src/Graph.Desktop/Graph.Desktop.csproj
```

### Run Standalone Blind Relay (Optional, for strict NATs)
```powershell
dotnet run --project src/Graph.Relay/Graph.Relay.csproj -- --port 47210
```

### Publish Portable Release Binaries
```powershell
dotnet publish src/Graph.Desktop/Graph.Desktop.csproj -c Release -r win-x64 --self-contained false -o dist/Graph-Desktop
dotnet publish src/Graph.Relay/Graph.Relay.csproj -c Release -r win-x64 --self-contained false -o dist/Graph-Relay
```

---

## License

MIT License — see [LICENSE](LICENSE).
