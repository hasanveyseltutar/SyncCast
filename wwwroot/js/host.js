(function () {
  "use strict";

  const el = (id) => document.getElementById(id);

  let latestSnapshot = null;
  let selectedNetworkUrl = "";
  let hostWs = null;
  let clockAnchorServerUs = 0;
  let clockAnchorPerfMs = performance.now();
  let lastDevicesKey = "";
  let lastNetworksKey = "";
  let lastRoutesKey = "";
  let userDraggingGain = false;
  let shuttingDown = false;

  // Rolling telemetry history (last 90 samples)
  const history = {
    bitrate: [],
    rtt: [],
    jitter: []
  };

  function showToast(msg) {
    const t = el("toast");
    t.textContent = msg;
    t.classList.add("show");
    clearTimeout(t._timer);
    t._timer = setTimeout(() => t.classList.remove("show"), 2600);
  }

  async function postConfig(payload) {
    try {
      const res = await fetch("/api/config", {
        method: "POST",
        headers: { "Content-Type": "application/json" },
        body: JSON.stringify(payload)
      });
      if (res.ok) {
        const snap = await res.json();
        applySnapshot(snap);
      }
    } catch (_) {
      showToast("Ayar güncellenemedi.");
    }
  }

  async function postRoute(payload) {
    try {
      const res = await fetch("/api/routes", {
        method: "POST",
        headers: { "Content-Type": "application/json" },
        body: JSON.stringify(payload)
      });
      if (!res.ok) {
        const err = await res.json().catch(() => ({}));
        showToast(err.error || "Yönlendirme güncellenemedi.");
      }
    } catch (_) {
      showToast("Yönlendirme isteği başarısız.");
    }
  }

  async function kickListener(id) {
    try {
      await fetch(`/api/listeners/${encodeURIComponent(id)}`, { method: "DELETE" });
      showToast("Dinleyici bağlantısı sonlandırıldı.");
    } catch (_) {}
  }

  function formatDb(val) {
    if (!val || val <= 0.0001) return "-∞ dB";
    const db = 20 * Math.log10(val);
    return `${db.toFixed(1)} dB`;
  }

  function renderQr(url) {
    if (!url) return;
    el("listenerUrlText").textContent = url;
    try {
      el("qrContainer").innerHTML = window.SyncCastQR.renderSvg(url);
    } catch (e) {
      el("qrContainer").innerHTML = `<span style="color:#111;font-size:12px;">QR hatası</span>`;
    }
  }

  function syncSelectNetworks(networks) {
    const key = networks.map(n => `${n.listenerUrl}|${n.kind}`).join(";");
    if (key === lastNetworksKey) return;
    lastNetworksKey = key;

    const sel = el("networkSelect");
    const prevIp = sel.selectedOptions[0]?.dataset?.ip || "";
    sel.innerHTML = "";
    networks.forEach(n => {
      const opt = document.createElement("option");
      opt.value = n.listenerUrl;
      opt.dataset.ip = n.ipAddress;
      opt.textContent = `[${n.kind}] ${n.ipAddress} (${n.interfaceName})`;
      sel.appendChild(opt);
    });

    const matched = prevIp ? networks.find(n => n.ipAddress === prevIp) : null;
    if (matched) {
      sel.value = matched.listenerUrl;
    } else if (networks.length > 0) {
      sel.value = networks[0].listenerUrl;
    }
    selectedNetworkUrl = sel.value;
    renderQr(selectedNetworkUrl);
  }

  function syncSelectDevices(devices, selectedId) {
    const key = devices.map(d => `${d.id}|${d.isDefault}`).join(";") + "::" + (selectedId || "");
    if (key === lastDevicesKey) return;
    lastDevicesKey = key;

    const sel = el("captureDeviceSelect");
    sel.innerHTML = `<option value="__default__">Varsayılan Windows Ses Çıkışı (Otomatik)</option>`;
    devices.forEach(d => {
      const opt = document.createElement("option");
      opt.value = d.id;
      opt.textContent = `${d.isDefault ? "★ " : ""}${d.name} (${Math.round(d.sampleRate / 1000)} kHz)`;
      sel.appendChild(opt);
    });
    sel.value = selectedId || "__default__";
  }

  function renderListeners(listeners) {
    el("listenerCountPill").textContent = `${listeners.length} bağlı`;
    const box = el("listenerList");
    if (!listeners.length) {
      box.innerHTML = `
        <div class="list-empty">
          Henüz bağlı dinleyici yok.<br>
          Yukarıdaki <strong>QR kodu</strong> telefon kamerasıyla okutup hemen katılabilirsin.
        </div>`;
      return;
    }

    box.innerHTML = "";
    listeners.forEach(l => {
      const rttClass = l.rttMs <= 25 ? "good" : (l.rttMs <= 80 ? "" : "warn");
      const jitClass = l.jitterMs <= 10 ? "good" : "warn";
      const item = document.createElement("div");
      item.className = "listener-item";
      item.innerHTML = `
        <div class="listener-top">
          <div>
            <div class="listener-name">${escapeHtml(l.name)}</div>
            <div class="listener-meta">${escapeHtml(l.deviceLabel)} · ${escapeHtml(l.remoteIp)}</div>
          </div>
          <button class="btn btn-sm btn-danger" data-kick="${escapeHtml(l.id)}">Ayır</button>
        </div>
        <div class="metric-pills">
          <span class="pill ${rttClass}">Ping: ${l.rttMs.toFixed(1)} ms</span>
          <span class="pill ${jitClass}">Jitter: ${l.jitterMs.toFixed(1)} ms</span>
          <span class="pill">Tampon: ${l.bufferMs.toFixed(0)} ms</span>
          <span class="pill">Lip-Sync: ${l.lipSyncMs >= 0 ? "+" : ""}${l.lipSyncMs} ms</span>
          <span class="pill">Drift: ${l.driftPpm >= 0 ? "+" : ""}${l.driftPpm} ppm</span>
          <span class="pill">Kayıp: ${l.packetsDropped}</span>
        </div>`;
      item.querySelector("[data-kick]").addEventListener("click", () => kickListener(l.id));
      box.appendChild(item);
    });
  }

  function renderRoutes(routes) {
    const structureKey = routes.map(r => `${r.deviceId}|${r.enabled}`).join(";");
    const box = el("routerList");

    if (!routes.length) {
      if (lastRoutesKey !== "__empty__") {
        lastRoutesKey = "__empty__";
        box.innerHTML = `
          <div class="list-empty">
            Bilgisayarda ek yerel ses çıkışı bulunamadı.<br>
            İkinci bir kulaklık (kablolu, USB veya harici BT adaptör) taktığında burada anında listelenir.
          </div>`;
      }
      return;
    }

    if (structureKey !== lastRoutesKey) {
      lastRoutesKey = structureKey;
      box.innerHTML = "";
      routes.forEach(r => {
        const div = document.createElement("div");
        div.className = "router-item";
        div.dataset.deviceId = r.deviceId;
        div.innerHTML = `
          <div class="router-top">
            <div>
              <div class="listener-name">${escapeHtml(r.deviceName)}</div>
              <div class="listener-meta" data-role="state">${escapeHtml(r.state)}</div>
            </div>
            <label class="switch">
              <input type="checkbox" ${r.enabled ? "checked" : ""} data-role="toggle">
              <span class="slider"></span>
            </label>
          </div>
          ${r.enabled ? `
          <div class="router-controls">
            <div class="field">
              <label><span>Ses Seviyesi</span><span class="mono" data-role="gainVal">${Math.round(r.gain * 100)}%</span></label>
              <input type="range" min="0" max="200" step="5" value="${Math.round(r.gain * 100)}" data-role="gain">
            </div>
            <div class="field">
              <label><span>Donanım Gecikmesi</span><span class="mono" data-role="delayVal">${r.delayMs} ms</span></label>
              <input type="range" min="0" max="400" step="5" value="${r.delayMs}" data-role="delay">
            </div>
          </div>` : ""}`;

        div.querySelector('[data-role="toggle"]').addEventListener("change", (ev) => {
          postRoute({ deviceId: r.deviceId, enabled: ev.target.checked });
        });

        const gainSlider = div.querySelector('[data-role="gain"]');
        if (gainSlider) {
          gainSlider.addEventListener("input", (ev) => {
            div.querySelector('[data-role="gainVal"]').textContent = `${ev.target.value}%`;
          });
          gainSlider.addEventListener("change", (ev) => {
            postRoute({ deviceId: r.deviceId, gain: Number(ev.target.value) / 100 });
          });
        }

        const delaySlider = div.querySelector('[data-role="delay"]');
        if (delaySlider) {
          delaySlider.addEventListener("input", (ev) => {
            div.querySelector('[data-role="delayVal"]').textContent = `${ev.target.value} ms`;
          });
          delaySlider.addEventListener("change", (ev) => {
            postRoute({ deviceId: r.deviceId, delayMs: Number(ev.target.value) });
          });
        }

        box.appendChild(div);
      });
    } else {
      // Lightweight live status text update without rebuilding DOM sliders
      routes.forEach(r => {
        const node = Array.from(box.children).find(c => c.dataset.deviceId === r.deviceId);
        if (!node) return;
        const st = node.querySelector('[data-role="state"]');
        if (st) {
          st.textContent = r.enabled
            ? `${r.state} · Tampon ${r.bufferFillMs.toFixed(0)} ms · Drift ${r.driftPpm >= 0 ? "+" : ""}${r.driftPpm} ppm`
            : r.state;
        }
      });
    }
  }

  function escapeHtml(s) {
    return String(s || "")
      .replace(/&/g, "&amp;")
      .replace(/</g, "&lt;")
      .replace(/>/g, "&gt;")
      .replace(/"/g, "&quot;");
  }

  function applySnapshot(snap) {
    latestSnapshot = snap;
    clockAnchorServerUs = snap.serverClockUs;
    clockAnchorPerfMs = performance.now();

    // Badges & streaming toggle
    const badge = el("streamBadge");
    badge.className = snap.isStreaming ? "badge live" : "badge paused";
    el("streamBadgeText").textContent = snap.isStreaming ? "CANLI YAYIN" : "DURAKLATILDI";
    el("btnToggleStream").textContent = snap.isStreaming ? "Yayını Duraklat" : "Yayını Başlat";
    el("btnToggleStream").className = snap.isStreaming ? "btn btn-danger" : "btn btn-success";

    el("captureStatusLine").textContent = `${snap.activeCaptureDeviceName} · ${snap.captureStatus}`;
    el("codecBadge").textContent = snap.codec === "ImaAdpcm" ? "IMA-ADPCM 4:1" : "PCM16 Kayıpsız";
    if (snap.roomPin) {
      el("roomPinText").textContent = snap.roomPin;
    }

    // KPIs
    el("kpiListeners").textContent = String(snap.listeners.length);
    el("kpiBitrate").textContent = `${Math.round(snap.outgoingBitrateKbps)} kbps`;
    el("kpiSavings").textContent = `Ham: ${Math.round(snap.rawBitrateKbps)} kbps`;
    el("kpiCompression").textContent = `${snap.compressionRatio.toFixed(2)}x`;
    el("kpiPps").textContent = `${snap.packetsPerSecond.toFixed(0)} pkt/sn`;
    el("totalFramesBadge").textContent = `${snap.totalFramesBroadcast.toLocaleString("tr-TR")} paket`;

    let avgRtt = 0, avgJitter = 0;
    if (snap.listeners.length > 0) {
      avgRtt = snap.listeners.reduce((s, l) => s + l.rttMs, 0) / snap.listeners.length;
      avgJitter = snap.listeners.reduce((s, l) => s + l.jitterMs, 0) / snap.listeners.length;
      el("kpiAvgRtt").textContent = `${avgRtt.toFixed(1)} ms`;
      el("kpiAvgJitter").textContent = `Jitter: ${avgJitter.toFixed(1)} ms`;
    } else {
      el("kpiAvgRtt").textContent = "—";
      el("kpiAvgJitter").textContent = "Jitter: —";
    }

    // VU Meters
    el("vuLeft").style.width = `${Math.min(100, snap.peakLeft * 100).toFixed(1)}%`;
    el("vuRight").style.width = `${Math.min(100, snap.peakRight * 100).toFixed(1)}%`;
    el("vuLeftDb").textContent = formatDb(snap.peakLeft);
    el("vuRightDb").textContent = formatDb(snap.peakRight);

    // Controls active states
    document.querySelectorAll("#sourceModeGroup .seg-btn").forEach(b => {
      b.classList.toggle("active", b.dataset.mode === snap.sourceMode);
    });
    document.querySelectorAll("#codecGroup .seg-btn").forEach(b => {
      b.classList.toggle("active", b.dataset.codec === snap.codec);
    });

    if (!userDraggingGain) {
      const pct = Math.round(snap.masterGain * 100);
      el("masterGainSlider").value = String(pct);
      el("masterGainValue").textContent = `${pct}%`;
    }
    el("syncOverlayToggle").checked = !!snap.syncPulseOverlay;

    const showSyncBar = snap.sourceMode === "SyncCalibration" || snap.syncPulseOverlay;
    el("syncCalibrationBox").classList.toggle("hidden", !showSyncBar);

    syncSelectNetworks(snap.networkEndpoints || []);
    syncSelectDevices(snap.audioDevices || [], snap.selectedCaptureDeviceId);
    renderListeners(snap.listeners || []);
    renderRoutes(snap.routedOutputs || []);

    // Push rolling history every ~250ms
    if (!applySnapshot._lastHist || performance.now() - applySnapshot._lastHist > 250) {
      applySnapshot._lastHist = performance.now();
      history.bitrate.push(snap.outgoingBitrateKbps);
      history.rtt.push(avgRtt);
      history.jitter.push(avgJitter);
      if (history.bitrate.length > 90) {
        history.bitrate.shift();
        history.rtt.shift();
        history.jitter.shift();
      }
      drawTelemetryChart();
    }

    drawScope(snap.waveformPreview || []);
  }

  function drawScope(samples) {
    const canvas = el("scopeCanvas");
    const ctx = canvas.getContext("2d");
    const w = canvas.width;
    const h = canvas.height;
    ctx.clearRect(0, 0, w, h);

    // Subtle grid
    ctx.strokeStyle = "rgba(148,163,184,0.1)";
    ctx.lineWidth = 1;
    ctx.beginPath();
    ctx.moveTo(0, h / 2);
    ctx.lineTo(w, h / 2);
    ctx.stroke();

    if (!samples.length) return;

    const grad = ctx.createLinearGradient(0, 0, w, 0);
    grad.addColorStop(0, "#10b981");
    grad.addColorStop(0.5, "#38bdf8");
    grad.addColorStop(1, "#a78bfa");

    ctx.strokeStyle = grad;
    ctx.lineWidth = 2.2;
    ctx.beginPath();
    for (let i = 0; i < samples.length; i++) {
      const x = (i / (samples.length - 1)) * w;
      const y = h / 2 - samples[i] * (h * 0.44);
      if (i === 0) ctx.moveTo(x, y);
      else ctx.lineTo(x, y);
    }
    ctx.stroke();
  }

  function drawTelemetryChart() {
    const canvas = el("telemetryCanvas");
    const ctx = canvas.getContext("2d");
    const w = canvas.width;
    const h = canvas.height;
    ctx.clearRect(0, 0, w, h);

    ctx.strokeStyle = "rgba(148,163,184,0.09)";
    ctx.lineWidth = 1;
    for (let r = 1; r <= 3; r++) {
      const y = (h / 4) * r;
      ctx.beginPath();
      ctx.moveTo(0, y);
      ctx.lineTo(w, y);
      ctx.stroke();
    }

    const drawSeries = (arr, maxVal, color) => {
      if (arr.length < 2) return;
      ctx.strokeStyle = color;
      ctx.lineWidth = 2;
      ctx.beginPath();
      for (let i = 0; i < arr.length; i++) {
        const x = (i / 89) * w;
        const norm = Math.min(1, arr[i] / maxVal);
        const y = h - 8 - norm * (h - 18);
        if (i === 0) ctx.moveTo(x, y);
        else ctx.lineTo(x, y);
      }
      ctx.stroke();
    };

    drawSeries(history.bitrate, 1650, "#38bdf8");
    drawSeries(history.rtt, 120, "#10b981");
    drawSeries(history.jitter, 60, "#f59e0b");
  }

  // 60fps visual pendulum synchronized directly to ServerClockUs % 1_000_000
  function animateSyncBar() {
    requestAnimationFrame(animateSyncBar);
    const box = el("syncCalibrationBox");
    if (box.classList.contains("hidden")) return;

    const canvas = el("syncCanvas");
    const ctx = canvas.getContext("2d");
    const w = canvas.width;
    const h = canvas.height;

    const estServerUs = clockAnchorServerUs + (performance.now() - clockAnchorPerfMs) * 1000;
    const phase = ((estServerUs % 1_000_000) + 1_000_000) % 1_000_000 / 1_000_000; // 0..1 every second

    // Flash intensity peaks right at phase == 0 (when the 1 kHz audio click fires!)
    const distToClick = Math.min(phase, 1 - phase);
    const flash = Math.max(0, 1 - distToClick / 0.08);

    ctx.fillStyle = "#06090f";
    ctx.fillRect(0, 0, w, h);

    if (flash > 0) {
      ctx.fillStyle = `rgba(245, 158, 11, ${flash * 0.25})`;
      ctx.fillRect(0, 0, w, h);
    }

    // Center target line
    const cx = w / 2;
    ctx.strokeStyle = flash > 0.2 ? "#fbbf24" : "rgba(251, 191, 36, 0.55)";
    ctx.lineWidth = flash > 0.2 ? 4 : 2;
    ctx.beginPath();
    ctx.moveTo(cx, 4);
    ctx.lineTo(cx, h - 4);
    ctx.stroke();

    // Sweeping marker: hits center exactly at phase = 0 (cos(2*pi*phase) or triangle wave centered at 0)
    // Use sinusoidal oscillation: sin(phase * PI) = 0 at phase=0,1; use cos(phase * 2 * PI) shifted?
    // Triangle wave: at phase=0 -> x = cx; phase=0.25 -> right; phase=0.5 -> cx; wait click is once per 1.0s!
    // Linear radar sweep wrapping around center: phase in [0..0.5) moves right from center, [0.5..1) approaches from left -> hits cx at phase = 0!
    const signedOffset = phase < 0.5 ? phase : (phase - 1.0); // -0.5 .. +0.5, crosses 0 at exact click!
    const ballX = cx + signedOffset * (w - 40);

    ctx.fillStyle = flash > 0.2 ? "#fde68a" : "#38bdf8";
    ctx.beginPath();
    ctx.arc(ballX, h / 2, 10 + flash * 5, 0, Math.PI * 2);
    ctx.fill();
  }

  function connectHostWs() {
    if (shuttingDown) return;
    const proto = location.protocol === "https:" ? "wss:" : "ws:";
    hostWs = new WebSocket(`${proto}//${location.host}/ws/host`);
    hostWs.onmessage = (ev) => {
      try {
        applySnapshot(JSON.parse(ev.data));
      } catch (_) {}
    };
    hostWs.onclose = () => {
      if (!shuttingDown) {
        setTimeout(connectHostWs, 1200);
      }
    };
    hostWs.onerror = () => {
      try { hostWs.close(); } catch (_) {}
    };
  }

  // Event bindings
  el("btnToggleStream").addEventListener("click", () => {
    if (!latestSnapshot) return;
    postConfig({ isStreaming: !latestSnapshot.isStreaming });
  });

  el("btnOpenTestClient").addEventListener("click", () => {
    const pin = latestSnapshot?.roomPin ? `?pin=${encodeURIComponent(latestSnapshot.roomPin)}` : "";
    window.open(`/listen${pin}`, "_blank");
  });

  el("btnRotatePin").addEventListener("click", async () => {
    try {
      const res = await fetch("/api/pin/rotate", { method: "POST" });
      if (res.ok) {
        applySnapshot(await res.json());
        showToast("Yeni 6 haneli Oda PIN'i ve QR kodu oluşturuldu!");
      }
    } catch (_) {
      showToast("PIN yenilenemedi.");
    }
  });

  el("btnRefreshDevices").addEventListener("click", async () => {
    const res = await fetch("/api/devices/refresh", { method: "POST" });
    if (res.ok) {
      applySnapshot(await res.json());
      showToast("Ses ve ağ cihazları yenilendi.");
    }
  });

  document.querySelectorAll("#sourceModeGroup .seg-btn").forEach(btn => {
    btn.addEventListener("click", () => postConfig({ sourceMode: btn.dataset.mode }));
  });

  document.querySelectorAll("#codecGroup .seg-btn").forEach(btn => {
    btn.addEventListener("click", () => postConfig({ codec: btn.dataset.codec }));
  });

  el("captureDeviceSelect").addEventListener("change", (ev) => {
    postConfig({ captureDeviceId: ev.target.value, sourceMode: "WasapiLoopback" });
  });

  const gainSlider = el("masterGainSlider");
  gainSlider.addEventListener("pointerdown", () => { userDraggingGain = true; });
  gainSlider.addEventListener("pointerup", () => { userDraggingGain = false; });
  gainSlider.addEventListener("input", (ev) => {
    el("masterGainValue").textContent = `${ev.target.value}%`;
  });
  gainSlider.addEventListener("change", (ev) => {
    userDraggingGain = false;
    postConfig({ masterGain: Number(ev.target.value) / 100 });
  });

  el("syncOverlayToggle").addEventListener("change", (ev) => {
    postConfig({ syncPulseOverlay: ev.target.checked });
  });

  el("networkSelect").addEventListener("change", (ev) => {
    selectedNetworkUrl = ev.target.value;
    renderQr(selectedNetworkUrl);
  });

  el("btnCopyUrl").addEventListener("click", async () => {
    if (!selectedNetworkUrl) return;
    try {
      await navigator.clipboard.writeText(selectedNetworkUrl);
      showToast("Bağlantı adresi kopyalandı!");
    } catch (_) {
      showToast(selectedNetworkUrl);
    }
  });

  // Full System Shutdown Modal & Action
  el("btnShutdownSystem").addEventListener("click", () => {
    el("shutdownModal").classList.remove("hidden");
  });

  el("btnCancelShutdown").addEventListener("click", () => {
    el("shutdownModal").classList.add("hidden");
  });

  el("shutdownModal").addEventListener("click", (ev) => {
    if (ev.target === el("shutdownModal")) {
      el("shutdownModal").classList.add("hidden");
    }
  });

  el("btnConfirmShutdown").addEventListener("click", async () => {
    const btn = el("btnConfirmShutdown");
    btn.disabled = true;
    btn.textContent = "Kapatılıyor...";
    shuttingDown = true;

    try {
      await fetch("/api/shutdown", { method: "POST" });
    } catch (_) {}

    if (hostWs) {
      try { hostWs.close(); } catch (_) {}
    }

    el("shutdownModal").classList.add("hidden");
    el("shutdownDoneOverlay").classList.remove("hidden");
    document.title = "SyncCast — Kapatıldı";
    setTimeout(() => { try { window.close(); } catch (_) {} }, 600);
  });

  connectHostWs();
  requestAnimationFrame(animateSyncBar);
})();
