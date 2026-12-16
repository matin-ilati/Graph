(() => {
  const state = {
    identity: { peerId: "", displayName: "User" },
    settings: {
      displayName: "User",
      bio: "Available on Graph",
      avatarColor: "#3b82f6",
      avatarDataUrl: null,
      language: "en",
      theme: "dark",
      bandwidthProfile: "Balanced20",
      micDeviceNumber: -1,
      speakerDeviceNumber: -1,
      vadEnabled: true,
      noiseGateEnabled: true,
      pushToTalkEnabled: false,
      pushToTalkKey: "V",
      screenShareFps: 5,
      screenShareQuality: 55,
      autoUpnpEnabled: true
    },
    localIp: "127.0.0.1",
    localInterfaces: [],
    wanIp: null,
    isConnected: true,
    rooms: [],
    lanRooms: [],
    activeRoomId: null,
    activeRoom: null,
    messages: [],
    peers: [],
    inputDevices: [],
    outputDevices: [],
    voiceState: { inVoice: false, isMuted: false, isDeafened: false, isScreenSharing: false },
    activeTab: "all",
    searchQuery: "",
    replyTo: null,
    recordingVoiceNote: false
  };

  const el = (id) => document.getElementById(id);

  function post(action, payload = {}) {
    if (window.chrome && window.chrome.webview) {
      window.chrome.webview.postMessage({ action, payload });
    }
  }

  function t(key) {
    const lang = state.settings.language === "fa" ? "fa" : "en";
    return (window.GRAPH_I18N[lang] && window.GRAPH_I18N[lang][key]) || key;
  }

  function applyLocalizationAndTheme() {
    const lang = state.settings.language === "fa" ? "fa" : "en";
    document.documentElement.lang = lang;
    document.documentElement.dir = lang === "fa" ? "rtl" : "ltr";
    document.documentElement.setAttribute("data-theme", state.settings.theme || "dark");

    document.querySelectorAll("[data-i18n]").forEach((node) => {
      node.textContent = t(node.getAttribute("data-i18n"));
    });
    document.querySelectorAll("[data-i18n-placeholder]").forEach((node) => {
      node.placeholder = t(node.getAttribute("data-i18n-placeholder"));
    });
    document.querySelectorAll("[data-i18n-title]").forEach((node) => {
      node.title = t(node.getAttribute("data-i18n-title"));
    });

    el("pttHint").textContent = state.settings.pushToTalkEnabled
      ? `PTT (${state.settings.pushToTalkKey})`
      : state.settings.vadEnabled
        ? "VAD / DTX"
        : "Open Mic";
  }

  function applyAvatarStyle(node, name, color, dataUrl) {
    if (!node) return;
    if (dataUrl) {
      node.style.backgroundImage = `url(${dataUrl})`;
      node.style.backgroundColor = "transparent";
      node.textContent = "";
    } else {
      node.style.backgroundImage = "none";
      node.style.backgroundColor = color || "#3b82f6";
      node.textContent = (name || "U").trim().charAt(0).toUpperCase();
    }
  }

  function renderIdentity() {
    const name = state.identity.displayName || state.settings.displayName || "User";
    const bio = state.settings.bio || "Available on Graph";
    const color = state.settings.avatarColor || "#3b82f6";
    const dataUrl = state.settings.avatarDataUrl || null;

    el("drawerName").textContent = name;
    el("drawerBio").textContent = bio;
    el("drawerPeerId").textContent = state.identity.peerId;
    el("topProfileName").textContent = name;

    applyAvatarStyle(el("drawerAvatar"), name, color, dataUrl);
    applyAvatarStyle(el("topAvatar"), name, color, dataUrl);
    applyAvatarStyle(el("profAvatarPreview"), name, color, dataUrl);

    el("localIpChip").textContent = state.wanIp
      ? `LAN: ${state.localIp} • WAN: ${state.wanIp}`
      : `LAN: ${state.localIp}`;
    el("drawerFooterIp").textContent = `LAN IP: ${state.localIp}`;
  }

  function renderRooms() {
    const container = el("roomsList");
    container.innerHTML = "";
    const q = state.searchQuery.trim().toLowerCase();

    const filtered = state.rooms.filter((r) => {
      if (q && !r.name.toLowerCase().includes(q)) return false;
      if (state.activeTab === "rooms" && r.roomId === "saved-notes") return false;
      if (state.activeTab === "chats" && r.voiceMemberCount > 0) return false;
      return true;
    });

    filtered.forEach((room) => {
      const item = document.createElement("div");
      item.className = "room-item" + (room.roomId === state.activeRoomId ? " active" : "");
      item.onclick = () => post("selectRoom", { roomId: room.roomId });

      const initials = (room.name || "G").trim().charAt(0).toUpperCase();
      item.innerHTML = `
        <div class="avatar">${escapeHtml(initials)}</div>
        <div class="room-meta">
          <div class="room-row">
            <span class="room-item-name">${escapeHtml(room.name)}</span>
            <span class="room-item-time">${formatShortTime(room.lastActivityUtc)}</span>
          </div>
          <div class="room-row">
            <span class="room-item-preview">${escapeHtml(room.lastMessagePreview || "")}</span>
            ${room.unreadCount > 0 ? `<span class="unread-badge">${room.unreadCount}</span>` : ""}
          </div>
        </div>
      `;
      container.appendChild(item);
    });
  }

  function renderLanRooms() {
    const wrap = el("lanDiscoverySection");
    const list = el("lanRoomsList");
    list.innerHTML = "";
    const others = (state.lanRooms || []).filter(
      (lr) => !state.rooms.some((r) => r.roomId === lr.roomId && r.isHost)
    );

    if (others.length === 0) {
      wrap.classList.add("hidden");
      return;
    }

    wrap.classList.remove("hidden");
    others.forEach((lr) => {
      const div = document.createElement("div");
      div.className = "lan-item";
      div.innerHTML = `
        <span><strong>${escapeHtml(lr.name)}</strong> (${escapeHtml(lr.hostIp)})</span>
        <span>${lr.voiceCount} 🎙</span>
      `;
      div.onclick = () => {
        el("joinInviteInput").value = `${lr.hostIp}:${lr.port}#`;
        openModal("modalJoin");
      };
      list.appendChild(div);
    });
  }

  function renderHeader() {
    const room = state.activeRoom || state.rooms.find((r) => r.roomId === state.activeRoomId);
    if (!room) return;

    el("activeRoomTitle").textContent = room.name;
    const voiceCount = state.peers.filter((p) => p.inVoice).length;
    const totalCount = Math.max(1, state.peers.length);
    const connText = room.roomId === "saved-notes"
      ? "Local Encrypted Storage (SQLite)"
      : state.isConnected
        ? `${totalCount} ${t("members")} • ${voiceCount} ${t("inVoiceCount")} • ${room.mode}`
        : `${t("disconnected")} • ${room.hostAddress}:${room.hostPort}`;
    el("activeRoomSubtitle").textContent = connText;

    el("btnReconnect").classList.toggle("hidden", room.roomId === "saved-notes" || state.isConnected);

    const badge = el("networkBadgeText");
    badge.textContent =
      room.mode === "relay"
        ? "Relay • E2EE (Domestic Net)"
        : "LAN / P2P • No International Net";

    el("btnCopyInvite").classList.toggle("hidden", room.roomId === "saved-notes");
    el("btnJoinVoiceHeader").classList.toggle("hidden", room.roomId === "saved-notes");

    const jBtn = el("btnJoinVoiceHeader");
    jBtn.classList.toggle("in-voice", state.voiceState.inVoice);
    el("btnJoinVoiceText").textContent = state.voiceState.inVoice ? t("inVoiceBtn") : t("joinVoice");

    // 3rd Voice Column visibility — ONLY shown when user has joined Voice Chat!
    const vp = el("voicePanel");
    vp.classList.toggle("collapsed", !state.voiceState.inVoice);
    vp.setAttribute("aria-hidden", String(!state.voiceState.inVoice));
  }

  function renderMessages() {
    const container = el("messagesContainer");
    container.innerHTML = "";
    state.messages.forEach((m) => appendMessageElement(m, false));
    container.scrollTop = container.scrollHeight;
  }

  function appendMessageElement(m, scroll = true) {
    const container = el("messagesContainer");
    const row = document.createElement("div");

    if (m.kind === "system") {
      row.className = "msg-row system";
      row.innerHTML = `<div class="system-pill">${escapeHtml(m.text)}</div>`;
      container.appendChild(row);
      if (scroll) container.scrollTop = container.scrollHeight;
      return;
    }

    row.className = "msg-row " + (m.isOutgoing ? "outgoing" : "incoming");
    let bodyHtml = "";

    if (m.kind === "voicenote") {
      const bars = (m.voiceWaveform || [0.3, 0.7, 0.5, 0.9, 0.4, 0.6, 0.8, 0.3])
        .slice(0, 28)
        .map((v) => `<span class="wave-bar" style="height:${Math.max(4, Math.round(v * 22))}px"></span>`)
        .join("");
      const secs = Math.max(1, Math.round((m.voiceNoteDurationMs || 1000) / 1000));
      bodyHtml = `
        <div class="voice-note-box">
          <button class="play-vn-btn" data-mid="${escapeHtml(m.messageId)}">▶</button>
          <div class="waveform">${bars}</div>
          <span style="font-size:11px;color:var(--text-secondary)">0:${secs.toString().padStart(2, "0")}</span>
        </div>
      `;
    } else if (m.kind === "file") {
      const kb = Math.max(1, Math.round((m.attachmentSize || 0) / 1024));
      bodyHtml = `
        <div class="file-card">
          <span>📎</span>
          <div style="flex:1;min-width:0">
            <div style="font-size:12.5px;font-weight:600">${escapeHtml(m.attachmentName || m.text)}</div>
            <div style="font-size:10.5px;color:var(--text-secondary)">${kb} KB • SHA-256</div>
          </div>
          ${
            m.attachmentLocalPath
              ? `<button class="file-open-btn" data-path="${escapeHtml(m.attachmentLocalPath)}">Open</button>`
              : ""
          }
        </div>
      `;
    } else {
      bodyHtml = `<div class="msg-text">${escapeHtml(m.text)}</div>`;
    }

    row.innerHTML = `
      <div class="bubble">
        ${!m.isOutgoing ? `<div class="msg-sender">${escapeHtml(m.senderName)}</div>` : ""}
        ${m.replyToPreview ? `<div class="msg-reply-quote">${escapeHtml(m.replyToPreview)}</div>` : ""}
        ${bodyHtml}
        <div class="msg-foot">
          <button class="msg-reply-btn">↩</button>
          <span>${escapeHtml(m.timestamp || "")}</span>
        </div>
      </div>
    `;

    const playBtn = row.querySelector(".play-vn-btn");
    if (playBtn) {
      playBtn.onclick = () => post("playVoiceNote", { roomId: state.activeRoomId, messageId: m.messageId });
    }
    const openBtn = row.querySelector(".file-open-btn");
    if (openBtn) {
      openBtn.onclick = () => post("openFile", { path: openBtn.getAttribute("data-path") });
    }
    row.querySelector(".msg-reply-btn").onclick = () => {
      state.replyTo = { id: m.messageId, preview: `${m.senderName}: ${m.text || m.kind}` };
      el("replyPreviewText").textContent = state.replyTo.preview;
      el("replyBar").classList.remove("hidden");
      el("messageInput").focus();
    };

    container.appendChild(row);
    if (scroll) container.scrollTop = container.scrollHeight;
  }

  function renderVoicePeers() {
    const grid = el("voicePeersGrid");
    grid.innerHTML = "";
    const voicePeers = (state.peers || []).filter((p) => p.inVoice);

    if (voicePeers.length === 0) {
      grid.innerHTML = `<div style="grid-column:1/-1;text-align:center;color:var(--text-secondary);font-size:12px;padding:24px 8px">${t("noVoicePeers")}</div>`;
      return;
    }

    voicePeers.forEach((p) => {
      const card = document.createElement("div");
      card.className = "voice-peer-card" + (p.isSpeaking ? " speaking" : "");
      const statusIcons = p.isScreenSharing
        ? "🖥 Sharing"
        : p.isDeafened
          ? "🔇 Deafened"
          : p.isMuted
            ? "🎙 Muted"
            : p.isSpeaking
              ? "🔊 Speaking"
              : "🎙 Ready";
      card.innerHTML = `
        <div class="voice-avatar" style="${p.avatarDataUrl ? `background-image:url(${p.avatarDataUrl});background-size:cover;background-position:center;` : `background:${escapeHtml(p.avatarColor || "#3b82f6")};`}">${p.avatarDataUrl ? "" : escapeHtml((p.displayName || "U").charAt(0).toUpperCase())}</div>
        <div class="voice-peer-name" title="${escapeHtml(p.bio || "")}">${escapeHtml(p.displayName)}</div>
        <div class="voice-peer-status">${statusIcons}</div>
        ${
          p.peerId !== state.identity.peerId
            ? `<input class="peer-vol-slider" type="range" min="0" max="2" step="0.05" value="${p.volume ?? 1}" />`
            : ""
        }
      `;
      const slider = card.querySelector(".peer-vol-slider");
      if (slider) {
        slider.oninput = (e) => post("setPeerVolume", { peerId: p.peerId, volume: parseFloat(e.target.value) });
      }
      grid.appendChild(card);
    });
  }

  function renderVoiceControls() {
    el("btnMute").classList.toggle("muted", state.voiceState.isMuted);
    el("btnDeafen").classList.toggle("muted", state.voiceState.isDeafened);
    el("btnScreenShare").classList.toggle("sharing", !!state.voiceState.isScreenSharing);
    el("btnVadToggle").classList.toggle("active", !!state.settings.vadEnabled);

    document.querySelectorAll(".bw-pill").forEach((b) => {
      b.classList.toggle("active", b.getAttribute("data-bw") === state.settings.bandwidthProfile);
    });
  }

  let selectedAvatarColor = "#3b82f6";

  function openProfileModal() {
    const name = state.identity.displayName || state.settings.displayName || "User";
    selectedAvatarColor = state.settings.avatarColor || "#3b82f6";
    el("profDisplayName").value = name;
    el("profBio").value = state.settings.bio || "";
    el("profPeerIdCode").textContent = state.identity.peerId || "";
    applyAvatarStyle(el("profAvatarPreview"), name, selectedAvatarColor, state.settings.avatarDataUrl);

    document.querySelectorAll(".swatch").forEach((s) => {
      s.classList.toggle("selected", s.getAttribute("data-color") === selectedAvatarColor);
    });
    openModal("modalProfile");
  }

  function populateSettingsModal() {
    el("setDisplayName").value = state.settings.displayName || state.identity.displayName;
    el("setBandwidth").value = state.settings.bandwidthProfile || "Balanced20";
    el("setScreenFps").value = String(state.settings.screenShareFps || 5);
    el("setVad").checked = !!state.settings.vadEnabled;
    el("setNoiseGate").checked = !!state.settings.noiseGateEnabled;
    el("setUpnp").checked = state.settings.autoUpnpEnabled !== false;
    el("setPtt").checked = !!state.settings.pushToTalkEnabled;
    el("setPttKey").value = state.settings.pushToTalkKey || "V";

    const micSel = el("setMicDevice");
    micSel.innerHTML = "";
    (state.inputDevices || []).forEach((d) => {
      const opt = document.createElement("option");
      opt.value = d.deviceNumber;
      opt.textContent = d.name;
      micSel.appendChild(opt);
    });
    micSel.value = String(state.settings.micDeviceNumber ?? -1);

    const spkSel = el("setSpeakerDevice");
    spkSel.innerHTML = "";
    (state.outputDevices || []).forEach((d) => {
      const opt = document.createElement("option");
      opt.value = d.deviceNumber;
      opt.textContent = d.name;
      spkSel.appendChild(opt);
    });
    spkSel.value = String(state.settings.speakerDeviceNumber ?? -1);
  }

  function openModal(id) {
    el(id).classList.add("open");
  }

  function closeAllModalsAndDrawer() {
    document.querySelectorAll(".modal").forEach((m) => m.classList.remove("open"));
    el("sideDrawer").classList.remove("open");
    el("drawerBackdrop").classList.remove("open");
  }

  function showToast(msg, type = "info") {
    const box = el("toastContainer");
    const node = document.createElement("div");
    node.className = "toast" + (type === "error" ? " toast--error" : "");
    node.textContent = msg;
    box.appendChild(node);
    setTimeout(() => node.remove(), type === "error" ? 6500 : 4200);
  }

  function formatShortTime(iso) {
    if (!iso) return "";
    const d = new Date(iso);
    return isNaN(d) ? "" : d.toLocaleTimeString([], { hour: "2-digit", minute: "2-digit" });
  }

  function escapeHtml(str) {
    return String(str ?? "")
      .replace(/&/g, "&amp;")
      .replace(/</g, "&lt;")
      .replace(/>/g, "&gt;")
      .replace(/"/g, "&quot;");
  }

  // Event Bindings
  el("btnMenu").onclick = () => {
    el("sideDrawer").classList.add("open");
    el("drawerBackdrop").classList.add("open");
  };
  el("drawerBackdrop").onclick = closeAllModalsAndDrawer;
  document.querySelectorAll(".modal-close").forEach((b) => (b.onclick = closeAllModalsAndDrawer));

  function populateHostInterfaces() {
    const sel = el("hostIpSelect");
    if (!sel) return;
    sel.innerHTML = "";
    const list = state.localInterfaces || [];
    if (list.length === 0) {
      const opt = document.createElement("option");
      opt.value = state.localIp;
      opt.textContent = state.localIp;
      sel.appendChild(opt);
      return;
    }
    list.forEach((iface) => {
      const opt = document.createElement("option");
      opt.value = iface.ipAddress;
      opt.textContent = `${iface.name} — ${iface.ipAddress}${iface.isVirtual ? " (Virtual)" : ""}`;
      sel.appendChild(opt);
    });
  }

  el("btnQuickHost").onclick = () => { populateHostInterfaces(); openModal("modalHost"); };
  el("btnQuickJoin").onclick = () => openModal("modalJoin");
  el("btnReconnect").onclick = () => post("reconnectRoom");
  el("btnTopProfile").onclick = openProfileModal;
  el("drawerHeaderBtn").onclick = () => { closeAllModalsAndDrawer(); openProfileModal(); };
  el("drawerProfile").onclick = () => { closeAllModalsAndDrawer(); openProfileModal(); };
  el("drawerHostRoom").onclick = () => { closeAllModalsAndDrawer(); populateHostInterfaces(); openModal("modalHost"); };
  el("drawerJoinRoom").onclick = () => { closeAllModalsAndDrawer(); openModal("modalJoin"); };
  el("drawerSettings").onclick = () => { closeAllModalsAndDrawer(); populateSettingsModal(); openModal("modalSettings"); };

  document.querySelectorAll(".swatch").forEach((s) => {
    s.onclick = () => {
      selectedAvatarColor = s.getAttribute("data-color");
      document.querySelectorAll(".swatch").forEach((x) => x.classList.remove("selected"));
      s.classList.add("selected");
      applyAvatarStyle(el("profAvatarPreview"), el("profDisplayName").value, selectedAvatarColor, state.settings.avatarDataUrl);
    };
  });
  el("btnPickAvatar").onclick = () => post("pickAvatarImage");
  el("btnRemoveAvatar").onclick = () => post("removeAvatar");
  el("btnCopyPeerId").onclick = () => post("copyText", { text: state.identity.peerId });
  el("btnSaveProfile").onclick = () => {
    post("updateProfile", {
      displayName: el("profDisplayName").value.trim() || state.identity.displayName,
      bio: el("profBio").value.trim(),
      avatarColor: selectedAvatarColor
    });
    closeAllModalsAndDrawer();
  };

  el("drawerToggleTheme").onclick = () => {
    state.settings.theme = state.settings.theme === "dark" ? "light" : "dark";
    post("updateSettings", state.settings);
    applyLocalizationAndTheme();
  };

  el("drawerToggleLang").onclick = () => {
    state.settings.language = state.settings.language === "fa" ? "en" : "fa";
    post("updateSettings", state.settings);
    applyLocalizationAndTheme();
    renderHeader();
    renderVoicePeers();
  };

  el("hostMode").onchange = (e) => {
    const isRelay = e.target.value === "relay";
    el("hostRelayField").classList.toggle("hidden", !isRelay);
    el("hostPortField").classList.toggle("hidden", isRelay);
    el("hostIpField").classList.toggle("hidden", isRelay);
  };

  el("btnConfirmHost").onclick = () => {
    post("hostRoom", {
      name: el("hostRoomName").value || "Graph Room",
      port: parseInt(el("hostPort").value, 10) || 47200,
      mode: el("hostMode").value,
      relay: el("hostRelayAddr").value.trim(),
      hostIp: el("hostIpSelect").value
    });
    closeAllModalsAndDrawer();
  };

  el("btnConfirmJoin").onclick = () => {
    post("joinRoom", { invite: el("joinInviteInput").value.trim() });
    closeAllModalsAndDrawer();
  };

  el("btnSaveSettings").onclick = () => {
    state.settings = {
      ...state.settings,
      displayName: el("setDisplayName").value.trim() || state.identity.displayName,
      micDeviceNumber: parseInt(el("setMicDevice").value, 10),
      speakerDeviceNumber: parseInt(el("setSpeakerDevice").value, 10),
      bandwidthProfile: el("setBandwidth").value,
      screenShareFps: parseInt(el("setScreenFps").value, 10) || 5,
      vadEnabled: el("setVad").checked,
      noiseGateEnabled: el("setNoiseGate").checked,
      autoUpnpEnabled: el("setUpnp").checked,
      pushToTalkEnabled: el("setPtt").checked,
      pushToTalkKey: (el("setPttKey").value || "V").trim().toUpperCase()
    };
    post("updateSettings", state.settings);
    closeAllModalsAndDrawer();
  };

  el("searchInput").oninput = (e) => {
    state.searchQuery = e.target.value;
    renderRooms();
  };

  document.querySelectorAll(".tab-btn").forEach((btn) => {
    btn.onclick = () => {
      document.querySelectorAll(".tab-btn").forEach((b) => b.classList.remove("active"));
      btn.classList.add("active");
      state.activeTab = btn.getAttribute("data-tab");
      renderRooms();
    };
  });

  function sendCurrentMessage() {
    const text = el("messageInput").value;
    if (!text.trim() || !state.activeRoomId) return;
    post("sendMessage", {
      roomId: state.activeRoomId,
      text,
      replyToId: state.replyTo?.id ?? null,
      replyToPreview: state.replyTo?.preview ?? null
    });
    el("messageInput").value = "";
    state.replyTo = null;
    el("replyBar").classList.add("hidden");
  }

  el("btnSend").onclick = sendCurrentMessage;
  el("messageInput").onkeydown = (e) => {
    if (e.key === "Enter" && !e.shiftKey) {
      e.preventDefault();
      sendCurrentMessage();
    }
  };
  el("btnCancelReply").onclick = () => {
    state.replyTo = null;
    el("replyBar").classList.add("hidden");
  };

  el("btnAttachFile").onclick = () => {
    if (state.activeRoomId) post("pickAndSendFile", { roomId: state.activeRoomId });
  };

  el("btnRecordVoiceNote").onclick = () => {
    if (!state.activeRoomId) return;
    if (!state.recordingVoiceNote) {
      state.recordingVoiceNote = true;
      el("btnRecordVoiceNote").classList.add("recording");
      post("startVoiceNote");
    } else {
      state.recordingVoiceNote = false;
      el("btnRecordVoiceNote").classList.remove("recording");
      post("stopAndSendVoiceNote", { roomId: state.activeRoomId });
    }
  };

  el("btnJoinVoiceHeader").onclick = () => {
    post(state.voiceState.inVoice ? "leaveVoice" : "joinVoice");
  };
  el("btnLeaveVoice").onclick = () => post("leaveVoice");
  el("btnMute").onclick = () => post("toggleMute");
  el("btnDeafen").onclick = () => post("toggleDeafen");
  el("btnScreenShare").onclick = () => post("toggleScreenShare");
  el("btnCopyInvite").onclick = () => post("copyInvite", { roomId: state.activeRoomId });

  el("btnExpandScreen").onclick = () => {
    const stage = el("screenStage");
    const expanded = stage.classList.toggle("expanded");
    el("btnExpandScreen").textContent = expanded ? t("collapse") : t("expand");
  };
  el("btnHideScreen").onclick = () => {
    el("screenStage").classList.add("collapsed");
  };

  el("btnVadToggle").onclick = () => {
    state.settings.vadEnabled = !state.settings.vadEnabled;
    post("updateSettings", state.settings);
    renderVoiceControls();
  };

  document.querySelectorAll(".bw-pill").forEach((pill) => {
    pill.onclick = () => {
      state.settings.bandwidthProfile = pill.getAttribute("data-bw");
      post("updateSettings", state.settings);
      renderVoiceControls();
    };
  });

  // WebView2 message listener
  if (window.chrome && window.chrome.webview) {
    window.chrome.webview.addEventListener("message", ({ data }) => {
      const { eventName, data: payload } = data;
      switch (eventName) {
        case "initState":
          state.identity = payload.identity;
          state.settings = payload.settings;
          state.localIp = payload.localIp;
          state.localInterfaces = payload.localInterfaces || [];
          state.wanIp = payload.wanIp || null;
          state.rooms = payload.rooms || [];
          state.activeRoomId = payload.activeRoomId;
          state.messages = payload.messages || [];
          state.lanRooms = payload.lanRooms || [];
          state.peers = payload.peers || [];
          state.inputDevices = payload.inputDevices || [];
          state.outputDevices = payload.outputDevices || [];
          state.voiceState = payload.voiceState || state.voiceState;
          applyLocalizationAndTheme();
          renderIdentity();
          renderRooms();
          renderLanRooms();
          renderHeader();
          renderMessages();
          renderVoicePeers();
          renderVoiceControls();
          break;

        case "roomsUpdated":
          state.rooms = payload || [];
          renderRooms();
          break;

        case "lanRooms":
          state.lanRooms = payload || [];
          renderLanRooms();
          break;

        case "roomSelected":
          state.activeRoom = payload.room;
          state.activeRoomId = payload.room.roomId;
          state.messages = payload.messages || [];
          state.peers = payload.peers || [];
          state.isConnected = payload.connected !== false;
          el("screenStage").classList.add("collapsed");
          renderRooms();
          renderHeader();
          renderMessages();
          renderVoicePeers();
          break;

        case "connectionState":
          if (payload.roomId === state.activeRoomId) {
            state.isConnected = !!payload.connected;
            renderHeader();
          }
          break;

        case "messageReceived":
          if (payload.roomId === state.activeRoomId) {
            state.messages.push(payload);
            appendMessageElement(payload, true);
          }
          break;

        case "peersUpdated":
          if (payload.roomId === state.activeRoomId) {
            state.peers = payload.peers || [];
            renderHeader();
            renderVoicePeers();
          }
          break;

        case "voiceStateChanged":
          state.voiceState = payload;
          if (!payload.inVoice) {
            el("screenStage").classList.add("collapsed");
          }
          renderHeader();
          renderVoiceControls();
          break;

        case "screenFrame": {
          const stage = el("screenStage");
          if (payload.isStop || !payload.dataUrl) {
            stage.classList.add("collapsed");
            el("screenStageImg").removeAttribute("src");
          } else {
            stage.classList.remove("collapsed");
            el("screenStageImg").src = payload.dataUrl;
            el("screenPresenterLabel").textContent = `${payload.senderName} — Screen`;
            el("screenResolutionChip").textContent = `${payload.width}×${payload.height}`;
          }
          break;
        }

        case "upnpStatus":
          if (payload.wanIp) {
            state.wanIp = payload.wanIp;
            renderIdentity();
          }
          if (payload.message) showToast(payload.message);
          break;

        case "micLevel":
          el("micMeterFill").style.width = `${Math.round((payload.level || 0) * 100)}%`;
          break;

        case "telemetry": {
          const totalKbps = ((payload.uploadKbps || 0) + (payload.downloadKbps || 0)).toFixed(1);
          el("telemetryText").textContent = `${payload.mode === "relay" ? "Relay" : "P2P"} • ${payload.pingMs || 0} ms • ${totalKbps} kbps`;
          break;
        }

        case "settingsUpdated":
          state.settings = payload;
          state.identity.displayName = payload.displayName || state.identity.displayName;
          applyLocalizationAndTheme();
          renderIdentity();
          renderVoiceControls();
          break;

        case "toast":
          showToast(payload.copied ? `${t("inviteCopied")} (${payload.message})` : payload.message, payload.type || "info");
          break;
      }
    });
  }

  post("ready");
})();
