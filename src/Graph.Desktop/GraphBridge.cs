using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Graph.Audio;
using Graph.Core.Crypto;
using Graph.Core.Discovery;
using Graph.Core.Models;
using Graph.Core.Network;
using Graph.Core.Storage;
using Microsoft.Web.WebView2.Wpf;
using Microsoft.Win32;

namespace Graph.Desktop;

/// <summary>
/// Bridges the WebView2 UI with Graph.Core networking/E2EE/SQLite and Graph.Audio Opus voice engine.
/// </summary>
public sealed class GraphBridge : IAsyncDisposable
{
    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) }
    };

    private readonly WebView2 _webView;
    private readonly Window _window;
    private readonly LocalStore _store;
    private readonly LanDiscoveryService _discovery = new();
    private readonly VoiceEngine _voice = new();
    private readonly ScreenCaptureService _screen = new();
    private readonly string _downloadsDir;

    private PeerIdentity _identity = null!;
    private AppSettings _settings = new();
    private GraphSession? _activeSession;
    private string? _activeRoomId;
    private bool _inVoice;
    private bool _isMuted;
    private bool _isDeafened;
    private bool _isScreenSharing;
    private string? _detectedWanIp;

    public GraphBridge(WebView2 webView, Window window)
    {
        _webView = webView;
        _window = window;
        _store = new LocalStore();
        _downloadsDir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Graph",
            "Downloads");
        Directory.CreateDirectory(_downloadsDir);

        _voice.EncodedVoiceFrameReady += OnLocalVoiceFrameReady;
        _voice.LocalMicLevelUpdated += OnLocalMicLevelUpdated;
        _screen.FrameCaptured += OnLocalScreenFrameCapturedAsync;
        _discovery.RoomsUpdated += rooms => PostEvent("lanRooms", rooms);
    }

    public AppSettings CurrentSettings => _settings;

    public async Task InitializeAsync()
    {
        _identity = await _store.GetOrCreateIdentityAsync();
        _settings = await _store.GetSettingsAsync();
        ApplyVoiceConfig();

        var rooms = await _store.GetRoomsAsync();
        if (rooms.Count == 0)
        {
            // Create a Telegram-style local "Saved Notes" room on first run
            var savedRoom = new RoomInfo
            {
                RoomId = "saved-notes",
                Name = _settings.Language == "fa" ? "پیام‌های ذخیره شده" : "Saved Notes",
                HostAddress = LanDiscoveryService.GetPreferredLocalIpAddress(),
                HostPort = _settings.DefaultListenPort,
                RoomKeyBase64 = Convert.ToBase64String(GraphCrypto.GenerateRoomKey()),
                Mode = RoomConnectionMode.LanDirect,
                IsHost = true,
                LastMessagePreview = _settings.Language == "fa" ? "فضای امن محلی شما" : "Your local encrypted space"
            };
            await _store.UpsertRoomAsync(savedRoom);
            await _store.SaveMessageAsync(new ChatMessage
            {
                RoomId = savedRoom.RoomId,
                SenderId = "system",
                SenderName = "Graph",
                Kind = ChatMessageKind.System,
                Text = _settings.Language == "fa"
                    ? "به گراف خوش آمدید! پیام‌ها و فایل‌های شما کاملاً محلی و رمزنگاری‌شده ذخیره می‌شوند. برای گفتگو با دوستان، یک اتاق بسازید یا کد دعوت را وارد کنید."
                    : "Welcome to Graph! All chats are stored locally and end-to-end encrypted. Host a room or paste an invite link to connect with friends without international internet.",
                IsOutgoing = false
            });
            rooms = await _store.GetRoomsAsync();
        }

        _discovery.Start(() => _activeSession?.BuildLanBeacon());
        await SendFullStateAsync(rooms);
    }

    public void SetPushToTalkPressed(bool pressed) => _voice.SetPushToTalkPressed(pressed);

    public async Task HandleWebMessageAsync(string rawJson)
    {
        try
        {
            using var doc = JsonDocument.Parse(rawJson);
            var root = doc.RootElement;
            var action = root.GetProperty("action").GetString();
            var payload = root.TryGetProperty("payload", out var p) ? p : default;

            switch (action)
            {
                case "ready":
                    await SendFullStateAsync(await _store.GetRoomsAsync());
                    break;

                case "selectRoom":
                    await SelectRoomAsync(payload.GetProperty("roomId").GetString() ?? "");
                    break;

                case "hostRoom":
                    await HostRoomAsync(
                        payload.GetProperty("name").GetString() ?? "Graph Room",
                        payload.TryGetProperty("port", out var pt) ? pt.GetInt32() : _settings.DefaultListenPort,
                        payload.TryGetProperty("mode", out var md) ? md.GetString() ?? "lan" : "lan",
                        payload.TryGetProperty("relay", out var rl) ? rl.GetString() ?? "" : "",
                        payload.TryGetProperty("hostIp", out var hi) ? hi.GetString() : null);
                    break;

                case "joinRoom":
                    await JoinRoomAsync(payload.GetProperty("invite").GetString() ?? "");
                    break;

                case "reconnectRoom":
                    await ReconnectActiveRoomAsync();
                    break;

                case "sendMessage":
                    await SendMessageAsync(
                        payload.GetProperty("roomId").GetString() ?? "",
                        payload.GetProperty("text").GetString() ?? "",
                        payload.TryGetProperty("replyToId", out var rId) ? rId.GetString() : null,
                        payload.TryGetProperty("replyToPreview", out var rPrev) ? rPrev.GetString() : null);
                    break;

                case "pickAndSendFile":
                    await PickAndSendFileAsync(payload.GetProperty("roomId").GetString() ?? "");
                    break;

                case "openFile":
                    OpenLocalFile(payload.GetProperty("path").GetString() ?? "");
                    break;

                case "startVoiceNote":
                    _voice.StartVoiceNoteRecording();
                    break;

                case "stopAndSendVoiceNote":
                    await StopAndSendVoiceNoteAsync(payload.GetProperty("roomId").GetString() ?? "");
                    break;

                case "playVoiceNote":
                    await PlayVoiceNoteAsync(
                        payload.GetProperty("roomId").GetString() ?? "",
                        payload.GetProperty("messageId").GetString() ?? "");
                    break;

                case "joinVoice":
                    await JoinVoiceAsync();
                    break;

                case "leaveVoice":
                    await LeaveVoiceAsync();
                    break;

                case "toggleMute":
                    await SetMuteAsync(!_isMuted, _isDeafened);
                    break;

                case "toggleDeafen":
                    await SetMuteAsync(_isMuted, !_isDeafened);
                    break;

                case "toggleScreenShare":
                    await ToggleScreenShareAsync();
                    break;

                case "setPeerVolume":
                    _voice.SetPeerVolume(
                        payload.GetProperty("peerId").GetString() ?? "",
                        payload.GetProperty("volume").GetSingle());
                    break;

                case "updateSettings":
                    await UpdateSettingsAsync(payload);
                    break;

                case "updateProfile":
                    await UpdateProfileAsync(payload);
                    break;

                case "pickAvatarImage":
                    await PickAvatarImageAsync();
                    break;

                case "removeAvatar":
                    await RemoveAvatarAsync();
                    break;

                case "copyText":
                    var txt = payload.GetProperty("text").GetString() ?? "";
                    await _window.Dispatcher.InvokeAsync(() => Clipboard.SetText(txt));
                    PostEvent("toast", new { type = "success", message = "Copied!" });
                    break;

                case "copyInvite":
                    await CopyRoomInviteAsync(payload.GetProperty("roomId").GetString() ?? "");
                    break;

                case "deleteRoom":
                    await DeleteRoomAsync(payload.GetProperty("roomId").GetString() ?? "");
                    break;
            }
        }
        catch (Exception ex)
        {
            PostEvent("toast", new { type = "error", message = ex.Message });
        }
    }

    private async Task SendFullStateAsync(List<RoomInfo> rooms)
    {
        if (_activeRoomId is null && rooms.Count > 0)
            _activeRoomId = rooms[0].RoomId;

        var messages = _activeRoomId is not null
            ? await _store.GetMessagesAsync(_activeRoomId)
            : new List<ChatMessage>();

        PostEvent("initState", new
        {
            identity = new { _identity.PeerId, _identity.DisplayName },
            settings = _settings,
            localIp = LanDiscoveryService.GetPreferredLocalIpAddress(),
            localInterfaces = LanDiscoveryService.GetLocalInterfaces(),
            wanIp = _detectedWanIp,
            rooms,
            activeRoomId = _activeRoomId,
            messages = messages.Select(ToUiMessage),
            lanRooms = _discovery.GetActiveRooms(),
            peers = _activeSession?.GetPeersSnapshot() ?? Array.Empty<PeerState>(),
            inputDevices = VoiceEngine.GetInputDevices(),
            outputDevices = VoiceEngine.GetOutputDevices(),
            voiceState = new { inVoice = _inVoice, isMuted = _isMuted, isDeafened = _isDeafened, isScreenSharing = _isScreenSharing }
        });
    }

    private async Task SelectRoomAsync(string roomId)
    {
        if (string.IsNullOrWhiteSpace(roomId))
            return;

        _activeRoomId = roomId;
        var rooms = await _store.GetRoomsAsync();
        var room = rooms.FirstOrDefault(r => r.RoomId == roomId);
        if (room is null)
            return;

        room.UnreadCount = 0;
        await _store.UpsertRoomAsync(room);

        string? connectionError = null;
        if (_activeSession is null || _activeSession.Room.RoomId != room.RoomId || !_activeSession.IsConnected)
        {
            try
            {
                await SwitchSessionAsync(room);
            }
            catch (Exception ex)
            {
                connectionError = ex.Message;
                PostEvent("toast", new { type = "error", message = ex.Message });
            }
        }

        var messages = await _store.GetMessagesAsync(roomId);
        PostEvent("roomSelected", new
        {
            room,
            inviteLink = room.RoomId == "saved-notes" ? "" : GraphCrypto.CreateInviteLink(room),
            messages = messages.Select(ToUiMessage),
            peers = _activeSession?.GetPeersSnapshot() ?? Array.Empty<PeerState>(),
            connected = room.RoomId == "saved-notes" || (_activeSession?.IsConnected ?? false),
            connectionError
        });
    }

    private async Task ReconnectActiveRoomAsync()
    {
        if (string.IsNullOrWhiteSpace(_activeRoomId) || _activeRoomId == "saved-notes")
            return;

        var rooms = await _store.GetRoomsAsync();
        var room = rooms.FirstOrDefault(r => r.RoomId == _activeRoomId);
        if (room is null)
            return;

        await SwitchSessionAsync(room);
        PostEvent("connectionState", new { roomId = room.RoomId, connected = _activeSession?.IsConnected ?? false });
    }

    private async Task HostRoomAsync(string name, int port, string mode, string relayEndpoint, string? selectedHostIp = null)
    {
        var key = GraphCrypto.GenerateRoomKey();
        var connMode = mode == "relay" ? RoomConnectionMode.Relay : RoomConnectionMode.LanDirect;

        string? relayHost = null;
        int relayPort = 47210;
        if (connMode == RoomConnectionMode.Relay)
        {
            if (!GraphCrypto.TryParseHostPort(relayEndpoint, 47210, out relayHost, out relayPort))
                throw new InvalidOperationException("Invalid relay address. Example: 192.168.1.50:47210");
        }

        var hostIp = string.IsNullOrWhiteSpace(selectedHostIp)
            ? LanDiscoveryService.GetPreferredLocalIpAddress()
            : selectedHostIp.Trim();

        var room = new RoomInfo
        {
            RoomId = Guid.NewGuid().ToString("N")[..12],
            Name = string.IsNullOrWhiteSpace(name) ? "Graph Room" : name.Trim(),
            HostAddress = hostIp,
            HostPort = port > 0 ? port : 47200,
            RelayAddress = relayHost,
            RelayPort = relayPort,
            RoomKeyBase64 = Convert.ToBase64String(key),
            Mode = connMode,
            IsHost = true,
            LastMessagePreview = "Room created"
        };

        await _store.UpsertRoomAsync(room);
        _activeRoomId = room.RoomId;
        await SwitchSessionAsync(room);

        var invite = GraphCrypto.CreateInviteLink(room);
        await _window.Dispatcher.InvokeAsync(() => Clipboard.SetText(invite));

        var rooms = await _store.GetRoomsAsync();
        PostEvent("roomsUpdated", rooms);
        await SelectRoomAsync(room.RoomId);
        PostEvent("toast", new { type = "success", message = invite, copied = true });
    }

    private async Task JoinRoomAsync(string inviteText)
    {
        if (!GraphCrypto.TryParseInviteLink(inviteText, out var target) || target is null)
            throw new InvalidOperationException("Invalid invite link or code.");

        var room = new RoomInfo
        {
            RoomId = GraphCrypto.ComputeSha256Hex(Convert.FromBase64String(target.RoomKeyBase64))[..12],
            Name = target.RoomName,
            HostAddress = target.Host,
            HostPort = target.Port,
            RelayAddress = target.Mode == RoomConnectionMode.Relay ? target.Host : null,
            RelayPort = target.Mode == RoomConnectionMode.Relay ? target.Port : 47210,
            RoomKeyBase64 = target.RoomKeyBase64,
            Mode = target.Mode,
            IsHost = false,
            LastMessagePreview = "Connected"
        };

        // Connect FIRST before saving — so unreachable rooms show clear error instead of fake 1-member room
        await SwitchSessionAsync(room);
        await _store.UpsertRoomAsync(room);
        _activeRoomId = room.RoomId;

        await Task.Delay(120);
        var rooms = await _store.GetRoomsAsync();
        PostEvent("roomsUpdated", rooms);
        await SelectRoomAsync(room.RoomId);
    }

    private async Task SwitchSessionAsync(RoomInfo room)
    {
        if (_inVoice)
            await LeaveVoiceAsync();

        if (_activeSession is not null)
        {
            await _activeSession.DisposeAsync();
            _activeSession = null;
        }

        if (room.RoomId == "saved-notes")
            return;

        var session = new GraphSession(
            _identity,
            room,
            _downloadsDir,
            _settings.Bio,
            _settings.AvatarColor,
            _settings.AvatarDataUrl);
        session.MessageReceived += msg => _ = HandleIncomingMessageAsync(msg);
        session.PeersChanged += peers => PostEvent("peersUpdated", new { roomId = room.RoomId, peers });
        session.VoiceFrameReceived += (peerId, opus) => _voice.FeedRemoteAudio(peerId, opus);
        session.ScreenFrameReceived += (peerId, senderName, w, h, isStop, jpeg) =>
        {
            PostEvent("screenFrame", new
            {
                peerId,
                senderName,
                width = w,
                height = h,
                isStop,
                dataUrl = isStop || jpeg.Length == 0 ? null : $"data:image/jpeg;base64,{Convert.ToBase64String(jpeg)}"
            });
        };
        session.TelemetryUpdated += t => PostEvent("telemetry", t);
        session.ConnectionChanged += connected => PostEvent("connectionState", new { roomId = room.RoomId, connected });
        session.StatusMessage += s => PostEvent("toast", new { type = "info", message = s });

        try
        {
            await session.StartAsync();
            _activeSession = session;
        }
        catch
        {
            await session.DisposeAsync();
            throw;
        }

        // Update actual bound port if host fell back to ephemeral port
        if (room.IsHost && session.ActualListenPort > 0 && room.HostPort != session.ActualListenPort)
        {
            room.HostPort = session.ActualListenPort;
            await _store.UpsertRoomAsync(room);
        }

        if (room.IsHost && room.Mode != RoomConnectionMode.Relay && _settings.AutoUpnpEnabled)
        {
            _ = TryMapHostPortViaUpnpAsync(room);
        }
    }

    private async Task HandleIncomingMessageAsync(ChatMessage msg)
    {
        await _store.SaveMessageAsync(msg);
        var rooms = await _store.GetRoomsAsync();
        var room = rooms.FirstOrDefault(r => r.RoomId == msg.RoomId);
        if (room is not null)
        {
            room.LastActivityUtc = msg.TimestampUtc;
            room.LastMessagePreview = msg.Kind == ChatMessageKind.VoiceNote ? "Voice Note" :
                                      msg.Kind == ChatMessageKind.File ? $"File: {msg.AttachmentName}" :
                                      msg.Text;
            if (_activeRoomId != msg.RoomId)
                room.UnreadCount++;
            await _store.UpsertRoomAsync(room);
        }

        PostEvent("messageReceived", ToUiMessage(msg));
        PostEvent("roomsUpdated", await _store.GetRoomsAsync());
    }

    private async Task SendMessageAsync(string roomId, string text, string? replyToId, string? replyToPreview)
    {
        if (string.IsNullOrWhiteSpace(text))
            return;

        var msg = new ChatMessage
        {
            RoomId = roomId,
            SenderId = _identity.PeerId,
            SenderName = _identity.DisplayName,
            Kind = ChatMessageKind.Text,
            Text = text.Trim(),
            ReplyToId = replyToId,
            ReplyToPreview = replyToPreview,
            TimestampUtc = DateTimeOffset.UtcNow,
            IsOutgoing = true
        };

        await _store.SaveMessageAsync(msg);
        if (_activeSession is not null && _activeSession.Room.RoomId == roomId)
            await _activeSession.SendChatMessageAsync(msg);

        await UpdateRoomPreviewAsync(roomId, msg.Text);
        PostEvent("messageReceived", ToUiMessage(msg));
        PostEvent("roomsUpdated", await _store.GetRoomsAsync());
    }

    private async Task PickAndSendFileAsync(string roomId)
    {
        string? filePath = null;
        await _window.Dispatcher.InvokeAsync(() =>
        {
            var dlg = new OpenFileDialog
            {
                Title = "Select file to send via Graph E2EE"
            };
            if (dlg.ShowDialog(_window) == true)
                filePath = dlg.FileName;
        });

        if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
            return;

        var info = new FileInfo(filePath);
        if (info.Length > 25 * 1024 * 1024)
            throw new InvalidOperationException("Max P2P file size in this version is 25 MB.");

        var bytes = await File.ReadAllBytesAsync(filePath);
        var sha = GraphCrypto.ComputeSha256Hex(bytes);

        var msg = new ChatMessage
        {
            RoomId = roomId,
            SenderId = _identity.PeerId,
            SenderName = _identity.DisplayName,
            Kind = ChatMessageKind.File,
            Text = info.Name,
            AttachmentName = info.Name,
            AttachmentSize = info.Length,
            AttachmentSha256 = sha,
            AttachmentLocalPath = filePath,
            TimestampUtc = DateTimeOffset.UtcNow,
            IsOutgoing = true
        };

        await _store.SaveMessageAsync(msg);
        if (_activeSession is not null && _activeSession.Room.RoomId == roomId)
            await _activeSession.SendFileAsync(filePath);

        await UpdateRoomPreviewAsync(roomId, $"File: {info.Name}");
        PostEvent("messageReceived", ToUiMessage(msg));
        PostEvent("roomsUpdated", await _store.GetRoomsAsync());
    }

    private async Task StopAndSendVoiceNoteAsync(string roomId)
    {
        var (opusPayload, durationMs, waveform) = _voice.StopVoiceNoteRecording();
        if (opusPayload.Length == 0 || durationMs < 250)
            return;

        var msg = new ChatMessage
        {
            RoomId = roomId,
            SenderId = _identity.PeerId,
            SenderName = _identity.DisplayName,
            Kind = ChatMessageKind.VoiceNote,
            Text = "Voice Note",
            VoiceNoteDurationMs = durationMs,
            VoiceNoteOpusPayload = opusPayload,
            VoiceWaveform = waveform,
            TimestampUtc = DateTimeOffset.UtcNow,
            IsOutgoing = true
        };

        await _store.SaveMessageAsync(msg);
        if (_activeSession is not null && _activeSession.Room.RoomId == roomId)
            await _activeSession.SendChatMessageAsync(msg);

        await UpdateRoomPreviewAsync(roomId, "Voice Note");
        PostEvent("messageReceived", ToUiMessage(msg));
        PostEvent("roomsUpdated", await _store.GetRoomsAsync());
    }

    private async Task PlayVoiceNoteAsync(string roomId, string messageId)
    {
        var messages = await _store.GetMessagesAsync(roomId);
        var target = messages.FirstOrDefault(m => m.MessageId == messageId);
        if (target?.VoiceNoteOpusPayload is not null)
        {
            _voice.PlayVoiceNote(target.VoiceNoteOpusPayload, () =>
                PostEvent("voiceNoteEnded", new { messageId }));
        }
    }

    private async Task JoinVoiceAsync()
    {
        if (_activeSession is null)
            throw new InvalidOperationException("Select or connect to a room first.");

        _inVoice = true;
        _voice.StartVoice();
        _voice.SetMuteState(_isMuted, _isDeafened);
        await _activeSession.SetVoiceStateAsync(_inVoice, _isMuted, _isDeafened, _isScreenSharing);
        PostEvent("voiceStateChanged", new { inVoice = _inVoice, isMuted = _isMuted, isDeafened = _isDeafened, isScreenSharing = _isScreenSharing });
    }

    private async Task LeaveVoiceAsync()
    {
        if (_isScreenSharing)
            await StopScreenShareInternalAsync();

        _inVoice = false;
        _voice.StopVoice();
        if (_activeSession is not null)
            await _activeSession.SetVoiceStateAsync(false, _isMuted, _isDeafened, false);
        PostEvent("voiceStateChanged", new { inVoice = false, isMuted = _isMuted, isDeafened = _isDeafened, isScreenSharing = false });
    }

    private async Task SetMuteAsync(bool muted, bool deafened)
    {
        _isMuted = muted;
        _isDeafened = deafened;
        if (_isDeafened)
            _isMuted = true;

        _voice.SetMuteState(_isMuted, _isDeafened);
        if (_activeSession is not null && _inVoice)
            await _activeSession.SetVoiceStateAsync(_inVoice, _isMuted, _isDeafened, _isScreenSharing);

        PostEvent("voiceStateChanged", new { inVoice = _inVoice, isMuted = _isMuted, isDeafened = _isDeafened, isScreenSharing = _isScreenSharing });
    }

    private async Task ToggleScreenShareAsync()
    {
        if (_activeSession is null || !_inVoice)
            throw new InvalidOperationException("Join a voice room first to share your screen.");

        if (!_isScreenSharing)
        {
            _isScreenSharing = true;
            _screen.Fps = _settings.ScreenShareFps;
            _screen.Quality = _settings.ScreenShareQuality;
            _screen.Start();
            await _activeSession.SetVoiceStateAsync(_inVoice, _isMuted, _isDeafened, true);
        }
        else
        {
            await StopScreenShareInternalAsync();
            await _activeSession.SetVoiceStateAsync(_inVoice, _isMuted, _isDeafened, false);
        }

        PostEvent("voiceStateChanged", new { inVoice = _inVoice, isMuted = _isMuted, isDeafened = _isDeafened, isScreenSharing = _isScreenSharing });
    }

    private async Task StopScreenShareInternalAsync()
    {
        _isScreenSharing = false;
        _screen.Stop();
        if (_activeSession is not null)
        {
            try
            {
                await _activeSession.SendScreenFrameAsync(0, 0, Array.Empty<byte>(), isStop: true);
            }
            catch
            {
            }
        }
        PostEvent("screenFrame", new { peerId = _identity.PeerId, senderName = _identity.DisplayName, width = 0, height = 0, isStop = true, dataUrl = (string?)null });
    }

    private async Task OnLocalScreenFrameCapturedAsync(int width, int height, byte[] jpegBytes)
    {
        if (!_isScreenSharing || _activeSession is null)
            return;

        await _activeSession.SendScreenFrameAsync(width, height, jpegBytes, isStop: false);
        PostEvent("screenFrame", new
        {
            peerId = _identity.PeerId,
            senderName = _identity.DisplayName,
            width,
            height,
            isStop = false,
            dataUrl = $"data:image/jpeg;base64,{Convert.ToBase64String(jpegBytes)}"
        });
    }

    private async Task TryMapHostPortViaUpnpAsync(RoomInfo room)
    {
        var localIp = LanDiscoveryService.GetPreferredLocalIpAddress();
        var result = await UpnpPortMapper.TryMapPortAsync(room.HostPort, localIp);
        if (!string.IsNullOrWhiteSpace(result.ExternalIp))
        {
            _detectedWanIp = result.ExternalIp;
            room.HostAddress = result.ExternalIp;
            await _store.UpsertRoomAsync(room);
            PostEvent("roomsUpdated", await _store.GetRoomsAsync());
        }
        PostEvent("upnpStatus", new { success = result.Success, wanIp = _detectedWanIp, localIp, message = result.Message });
    }

    private async Task UpdateSettingsAsync(JsonElement payload)
    {
        var updated = JsonSerializer.Deserialize<AppSettings>(payload.GetRawText(), JsonOpts);
        if (updated is null)
            return;

        _settings = updated;
        await _store.SaveSettingsAsync(_settings);
        if (!string.IsNullOrWhiteSpace(_settings.DisplayName))
        {
            await _store.UpdateDisplayNameAsync(_settings.DisplayName);
            _identity = _identity with { DisplayName = _settings.DisplayName.Trim() };
        }

        if (_activeSession is not null)
        {
            await _activeSession.UpdateLocalProfileAsync(
                _identity.DisplayName,
                _settings.Bio,
                _settings.AvatarColor,
                _settings.AvatarDataUrl);
        }

        ApplyVoiceConfig();
        PostEvent("settingsUpdated", _settings);
    }

    private async Task UpdateProfileAsync(JsonElement payload)
    {
        var name = payload.TryGetProperty("displayName", out var dn) ? dn.GetString()?.Trim() : null;
        var bio = payload.TryGetProperty("bio", out var b) ? b.GetString()?.Trim() ?? "" : _settings.Bio;
        var color = payload.TryGetProperty("avatarColor", out var c) ? c.GetString() ?? _settings.AvatarColor : _settings.AvatarColor;

        if (!string.IsNullOrWhiteSpace(name))
        {
            _settings.DisplayName = name;
            await _store.UpdateDisplayNameAsync(name);
            _identity = _identity with { DisplayName = name };
        }

        _settings.Bio = bio;
        _settings.AvatarColor = color;
        await _store.SaveSettingsAsync(_settings);

        if (_activeSession is not null)
        {
            await _activeSession.UpdateLocalProfileAsync(
                _identity.DisplayName,
                _settings.Bio,
                _settings.AvatarColor,
                _settings.AvatarDataUrl);
        }

        PostEvent("settingsUpdated", _settings);
        PostEvent("toast", new { type = "success", message = "Profile updated!" });
    }

    private async Task PickAvatarImageAsync()
    {
        string? filePath = null;
        await _window.Dispatcher.InvokeAsync(() =>
        {
            var dlg = new OpenFileDialog
            {
                Title = "Choose Profile Avatar",
                Filter = "Images|*.png;*.jpg;*.jpeg;*.webp;*.bmp"
            };
            if (dlg.ShowDialog(_window) == true)
                filePath = dlg.FileName;
        });

        if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
            return;

        string? dataUrl = null;
        await _window.Dispatcher.InvokeAsync(() =>
        {
            var bmp = new BitmapImage();
            bmp.BeginInit();
            bmp.CacheOption = BitmapCacheOption.OnLoad;
            bmp.UriSource = new Uri(filePath);
            bmp.EndInit();

            const double maxDim = 128.0;
            var scale = Math.Min(1.0, maxDim / Math.Max(bmp.PixelWidth, bmp.PixelHeight));
            BitmapSource src = scale < 1.0
                ? new TransformedBitmap(bmp, new ScaleTransform(scale, scale))
                : bmp;

            var encoder = new JpegBitmapEncoder { QualityLevel = 82 };
            encoder.Frames.Add(BitmapFrame.Create(src));
            using var ms = new MemoryStream();
            encoder.Save(ms);
            dataUrl = $"data:image/jpeg;base64,{Convert.ToBase64String(ms.ToArray())}";
        });

        if (!string.IsNullOrEmpty(dataUrl))
        {
            _settings.AvatarDataUrl = dataUrl;
            await _store.SaveSettingsAsync(_settings);
            if (_activeSession is not null)
            {
                await _activeSession.UpdateLocalProfileAsync(
                    _identity.DisplayName,
                    _settings.Bio,
                    _settings.AvatarColor,
                    _settings.AvatarDataUrl);
            }
            PostEvent("settingsUpdated", _settings);
        }
    }

    private async Task RemoveAvatarAsync()
    {
        _settings.AvatarDataUrl = null;
        await _store.SaveSettingsAsync(_settings);
        if (_activeSession is not null)
        {
            await _activeSession.UpdateLocalProfileAsync(
                _identity.DisplayName,
                _settings.Bio,
                _settings.AvatarColor,
                null);
        }
        PostEvent("settingsUpdated", _settings);
    }

    private async Task CopyRoomInviteAsync(string roomId)
    {
        var rooms = await _store.GetRoomsAsync();
        var room = rooms.FirstOrDefault(r => r.RoomId == roomId);
        if (room is null || room.RoomId == "saved-notes")
            return;

        var link = GraphCrypto.CreateInviteLink(room);
        await _window.Dispatcher.InvokeAsync(() => Clipboard.SetText(link));
        PostEvent("toast", new { type = "success", message = link, copied = true });
    }

    private async Task DeleteRoomAsync(string roomId)
    {
        if (roomId == "saved-notes")
            return;

        if (_activeSession?.Room.RoomId == roomId)
        {
            await LeaveVoiceAsync();
            await _activeSession.DisposeAsync();
            _activeSession = null;
        }

        await _store.DeleteRoomAsync(roomId);
        var rooms = await _store.GetRoomsAsync();
        _activeRoomId = rooms.FirstOrDefault()?.RoomId;
        PostEvent("roomsUpdated", rooms);
        if (_activeRoomId is not null)
            await SelectRoomAsync(_activeRoomId);
    }

    private void ApplyVoiceConfig()
    {
        _voice.Configure(
            bitrateBps: (int)_settings.BandwidthProfile,
            vadEnabled: _settings.VadEnabled,
            vadThreshold: _settings.VadThreshold,
            noiseGateEnabled: _settings.NoiseGateEnabled,
            pushToTalkEnabled: _settings.PushToTalkEnabled,
            inputGain: _settings.InputGain,
            micDeviceNumber: _settings.MicDeviceNumber,
            speakerDeviceNumber: _settings.SpeakerDeviceNumber);
        _screen.Fps = _settings.ScreenShareFps;
        _screen.Quality = _settings.ScreenShareQuality;
    }

    private async Task UpdateRoomPreviewAsync(string roomId, string preview)
    {
        var rooms = await _store.GetRoomsAsync();
        var room = rooms.FirstOrDefault(r => r.RoomId == roomId);
        if (room is not null)
        {
            room.LastActivityUtc = DateTimeOffset.UtcNow;
            room.LastMessagePreview = preview;
            await _store.UpsertRoomAsync(room);
        }
    }

    private void OnLocalVoiceFrameReady(byte[] opusFrame, float rms, bool isSpeaking)
    {
        if (_activeSession is not null && _inVoice && !_isMuted)
            _ = _activeSession.SendVoiceFrameAsync(opusFrame, isSpeaking);
    }

    private void OnLocalMicLevelUpdated(float rms, bool isTransmitting)
    {
        PostEvent("micLevel", new { level = Math.Clamp(rms * 6f, 0f, 1f), transmitting = isTransmitting });
    }

    private static void OpenLocalFile(string path)
    {
        if (File.Exists(path))
        {
            Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
        }
    }

    private static object ToUiMessage(ChatMessage m) => new
    {
        m.MessageId,
        m.RoomId,
        m.SenderId,
        m.SenderName,
        kind = m.Kind.ToString().ToLowerInvariant(),
        m.Text,
        m.ReplyToId,
        m.ReplyToPreview,
        m.AttachmentName,
        m.AttachmentSize,
        m.AttachmentLocalPath,
        m.VoiceNoteDurationMs,
        m.VoiceWaveform,
        timestamp = m.TimestampUtc.ToLocalTime().ToString("HH:mm"),
        m.IsOutgoing
    };

    private void PostEvent(string eventName, object data)
    {
        var json = JsonSerializer.Serialize(new { eventName, data }, JsonOpts);
        _window.Dispatcher.InvokeAsync(() =>
        {
            try
            {
                _webView.CoreWebView2?.PostWebMessageAsJson(json);
            }
            catch
            {
            }
        });
    }

    public async ValueTask DisposeAsync()
    {
        _screen.Dispose();
        _discovery.Dispose();
        _voice.Dispose();
        if (_activeSession is not null)
            await _activeSession.DisposeAsync();
        _store.Dispose();
    }
}
