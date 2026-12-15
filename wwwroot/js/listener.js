(function () {
  "use strict";

  const el = (id) => document.getElementById(id);

  // Restore saved user preferences & read QR-embedded PIN from URL
  const savedName = localStorage.getItem("synccast_name") || "";
  const savedSync = Number(localStorage.getItem("synccast_lipsync") || "0");
  const urlPin = (new URLSearchParams(location.search).get("pin") || "").trim();

  el("nicknameInput").value = savedName;
  el("lipSyncSlider").value = String(savedSync);
  el("lipSyncLabel").textContent = `${savedSync >= 0 ? "+" : ""}${savedSync} ms`;

  if (urlPin) {
    el("pinInput").value = urlPin;
    el("pinAutoBadge").classList.remove("hidden");
  }

  let isListening = false;
  let isMuted = false;
  let syncPulseFlash = 0;

  const engine = new window.SyncCastAudioEngine({
    onState(state, message) {
      const badge = el("connBadge");
      const text = el("connText");
      text.textContent = message;
      if (state === "connected") {
        badge.className = "badge live";
      } else if (state === "connecting" || state === "reconnecting") {
        badge.className = "badge paused";
      } else {
        badge.className = "badge";
      }
    },
    onWelcome(msg) {
      if (!el("nicknameInput").value.trim() && msg.name) {
        el("nicknameInput").placeholder = msg.name;
      }
    },
    onHostShutdown() {
      isListening = false;
      const btn = el("btnListenToggle");
      btn.textContent = "Dinlemeye Başla";
      btn.classList.remove("active");
    },
    onSyncPulse() {
      syncPulseFlash = 1.0;
    },
    onStats(s) {
      el("statRtt").textContent = `${s.rttMs} ms`;
      el("statJitter").textContent = `${s.jitterMs} ms`;
      el("statBuffer").textContent = `${Math.round(s.bufferMs)} ms`;
      el("statDrift").textContent = `${s.driftPpm >= 0 ? "+" : ""}${s.driftPpm} ppm`;
      el("statCodec").textContent = s.codec;
    }
  });

  engine.setLipSyncMs(savedSync);

  function setLipSync(val) {
    const clamped = Math.max(-200, Math.min(350, val));
    el("lipSyncSlider").value = String(clamped);
    el("lipSyncLabel").textContent = `${clamped >= 0 ? "+" : ""}${clamped} ms`;
    engine.setLipSyncMs(clamped);
    localStorage.setItem("synccast_lipsync", String(clamped));
  }

  async function verifyPinBeforeConnect(pin) {
    if (!pin) {
      el("connBadge").className = "badge paused";
      el("connText").textContent = "Lütfen 6 haneli Oda PIN kodunu girin";
      return false;
    }
    try {
      const res = await fetch(`/api/auth/verify?pin=${encodeURIComponent(pin)}`);
      const data = await res.json().catch(() => ({}));
      if (!res.ok || !data.valid) {
        el("connBadge").className = "badge paused";
        el("connText").textContent = data.error || "Oda PIN kodu hatalı";
        return false;
      }
      return true;
    } catch (_) {
      el("connBadge").className = "badge paused";
      el("connText").textContent = "Sunucuya erişilemedi";
      return false;
    }
  }

  async function toggleListen() {
    const btn = el("btnListenToggle");
    if (!isListening) {
      const pin = el("pinInput").value.trim();
      const ok = await verifyPinBeforeConnect(pin);
      if (!ok) return;

      // Turn off background WAV mode if active
      if (el("bgWavToggle").checked) {
        el("bgWavToggle").checked = false;
        stopBgWav();
      }
      isListening = true;
      btn.textContent = "Dinlemeyi Durdur";
      btn.classList.add("active");
      const name = el("nicknameInput").value.trim();
      if (name) localStorage.setItem("synccast_name", name);
      await engine.start(name, pin);
    } else {
      isListening = false;
      btn.textContent = "Dinlemeye Başla";
      btn.classList.remove("active");
      engine.stop();
    }
  }

  async function startBgWav() {
    const pin = el("pinInput").value.trim();
    const ok = await verifyPinBeforeConnect(pin);
    if (!ok) {
      el("bgWavToggle").checked = false;
      return;
    }
    if (isListening) toggleListen();
    const audio = el("bgAudioPlayer");
    audio.src = `/stream/live.wav?pin=${encodeURIComponent(pin)}&t=${Date.now()}`;
    audio.classList.remove("hidden");
    audio.play().catch(() => {});
    el("connBadge").className = "badge live";
    el("connText").textContent = "Arka Plan WAV Akışı Aktif";
  }

  function stopBgWav() {
    const audio = el("bgAudioPlayer");
    audio.pause();
    audio.removeAttribute("src");
    audio.load();
    audio.classList.add("hidden");
    if (!isListening) {
      el("connBadge").className = "badge";
      el("connText").textContent = "Bağlanmaya Hazır";
    }
  }

  el("btnListenToggle").addEventListener("click", toggleListen);

  el("nicknameInput").addEventListener("change", (ev) => {
    const name = ev.target.value.trim();
    localStorage.setItem("synccast_name", name);
    engine.setNickname(name);
  });

  el("volSlider").addEventListener("input", (ev) => {
    const pct = Number(ev.target.value);
    el("volLabel").textContent = `${pct}%`;
    engine.setVolume(pct / 100);
  });

  el("btnMute").addEventListener("click", () => {
    isMuted = !isMuted;
    engine.setMuted(isMuted);
    el("btnMute").textContent = isMuted ? "Sesi Aç" : "Sessize Al";
    el("btnMute").classList.toggle("btn-danger", isMuted);
  });

  el("lipSyncSlider").addEventListener("input", (ev) => setLipSync(Number(ev.target.value)));
  el("btnSyncMinus").addEventListener("click", () => setLipSync(Number(el("lipSyncSlider").value) - 10));
  el("btnSyncPlus").addEventListener("click", () => setLipSync(Number(el("lipSyncSlider").value) + 10));
  el("btnSyncReset").addEventListener("click", () => setLipSync(0));

  document.querySelectorAll("#bufferProfileGroup .seg-btn").forEach(btn => {
    btn.addEventListener("click", () => {
      document.querySelectorAll("#bufferProfileGroup .seg-btn").forEach(b => b.classList.remove("active"));
      btn.classList.add("active");
      engine.setBufferProfile(Number(btn.dataset.ms));
    });
  });

  document.querySelectorAll("#eqPresetGroup .seg-btn").forEach(btn => {
    btn.addEventListener("click", () => {
      document.querySelectorAll("#eqPresetGroup .seg-btn").forEach(b => b.classList.remove("active"));
      btn.classList.add("active");
      engine.setEqPreset(btn.dataset.eq);
    });
  });

  el("bgWavToggle").addEventListener("change", (ev) => {
    if (ev.target.checked) startBgWav();
    else stopBgWav();
  });

  // Mini spectrum visualizer
  const specCanvas = el("miniSpecCanvas");
  const specCtx = specCanvas.getContext("2d");
  const bins = new Uint8Array(128);

  function drawMiniSpectrum() {
    requestAnimationFrame(drawMiniSpectrum);
    const w = specCanvas.width;
    const h = specCanvas.height;
    specCtx.clearRect(0, 0, w, h);

    if (syncPulseFlash > 0.02) {
      specCtx.fillStyle = `rgba(245, 158, 11, ${syncPulseFlash * 0.35})`;
      specCtx.fillRect(0, 0, w, h);
      syncPulseFlash *= 0.85;
    }

    const active = isListening && engine.getSpectrumData(bins);
    const bars = 36;
    const barW = (w - (bars - 1) * 3) / bars;

    for (let i = 0; i < bars; i++) {
      const mag = active ? bins[i + 1] / 255 : 0.04;
      const bh = Math.max(4, mag * (h - 8));
      const x = i * (barW + 3);
      const y = h - bh;
      specCtx.fillStyle = active
        ? (mag > 0.72 ? "#f59e0b" : "#38bdf8")
        : "rgba(148,163,184,0.2)";
      specCtx.fillRect(x, y, barW, bh);
    }
  }

  requestAnimationFrame(drawMiniSpectrum);
})();
