/**
 * SyncCast Mobile / Browser Audio Synchronization Engine
 * - Bit-exact Stereo IMA-ADPCM 4:1 decoder + PCM16 decoder
 * - NTP-style Cristian's algorithm clock synchronization (min-RTT sliding filter)
 * - PI-controlled Adaptive Jitter Buffer & Clock-Drift Compensation (via AudioBufferSourceNode.playbackRate)
 * - Works over plain LAN HTTP (no HTTPS/AudioWorklet SecureContext requirement) on iOS Safari, Android Chrome & Desktop
 */
(function (global) {
  "use strict";

  const INDEX_TABLE = new Int8Array([
    -1, -1, -1, -1, 2, 4, 6, 8,
    -1, -1, -1, -1, 2, 4, 6, 8
  ]);

  const STEP_TABLE = new Int16Array([
    7, 8, 9, 10, 11, 12, 13, 14, 16, 17,
    19, 21, 23, 25, 28, 31, 34, 37, 41, 45,
    50, 55, 60, 66, 73, 80, 88, 97, 107, 118,
    130, 143, 157, 173, 190, 209, 230, 253, 279, 307,
    337, 371, 408, 449, 494, 544, 598, 658, 724, 796,
    876, 963, 1060, 1166, 1282, 1411, 1552, 1707, 1878, 2066,
    2272, 2499, 2749, 3024, 3327, 3660, 4026, 4428, 4871, 5358,
    5894, 6484, 7132, 7845, 8630, 9493, 10442, 11487, 12635, 13899,
    15289, 16818, 18500, 20350, 22385, 24623, 27086, 29794, 32767
  ]);

  function decodeImaAdpcmStereo(view, payloadOffset, frameSamples, outL, outR) {
    let predL = view.getInt16(payloadOffset, true);
    let idxL = view.getUint8(payloadOffset + 2);
    if (idxL > 88) idxL = 88;
    let predR = view.getInt16(payloadOffset + 4, true);
    let idxR = view.getUint8(payloadOffset + 6);
    if (idxR > 88) idxR = 88;

    const inv = 1 / 32768;
    outL[0] = predL * inv;
    outR[0] = predR * inv;

    let pos = payloadOffset + 8;
    for (let i = 1; i < frameSamples; i++) {
      const packed = view.getUint8(pos++);
      const nibL = packed & 0x0F;
      const nibR = (packed >>> 4) & 0x0F;

      // Left channel
      let step = STEP_TABLE[idxL];
      let delta = step >> 3;
      if (nibL & 4) delta += step;
      if (nibL & 2) delta += step >> 1;
      if (nibL & 1) delta += step >> 2;
      predL += (nibL & 8) ? -delta : delta;
      if (predL > 32767) predL = 32767;
      else if (predL < -32768) predL = -32768;
      idxL += INDEX_TABLE[nibL];
      if (idxL < 0) idxL = 0;
      else if (idxL > 88) idxL = 88;
      outL[i] = predL * inv;

      // Right channel
      step = STEP_TABLE[idxR];
      delta = step >> 3;
      if (nibR & 4) delta += step;
      if (nibR & 2) delta += step >> 1;
      if (nibR & 1) delta += step >> 2;
      predR += (nibR & 8) ? -delta : delta;
      if (predR > 32767) predR = 32767;
      else if (predR < -32768) predR = -32768;
      idxR += INDEX_TABLE[nibR];
      if (idxR < 0) idxR = 0;
      else if (idxR > 88) idxR = 88;
      outR[i] = predR * inv;
    }
  }

  function decodePcm16Stereo(view, payloadOffset, frameSamples, outL, outR) {
    const inv = 1 / 32768;
    let pos = payloadOffset;
    for (let i = 0; i < frameSamples; i++) {
      outL[i] = view.getInt16(pos, true) * inv;
      outR[i] = view.getInt16(pos + 2, true) * inv;
      pos += 4;
    }
  }

  function createSilentWavDataUri() {
    // 1-second 8kHz mono silent WAV so mobile browsers keep WebAudio awake
    const numSamples = 8000;
    const buf = new ArrayBuffer(44 + numSamples);
    const v = new DataView(buf);
    const wStr = (off, s) => { for (let i = 0; i < s.length; i++) v.setUint8(off + i, s.charCodeAt(i)); };
    wStr(0, "RIFF");
    v.setUint32(4, 36 + numSamples, true);
    wStr(8, "WAVE");
    wStr(12, "fmt ");
    v.setUint32(16, 16, true);
    v.setUint16(20, 1, true);
    v.setUint16(22, 1, true);
    v.setUint32(24, 8000, true);
    v.setUint32(28, 8000, true);
    v.setUint16(32, 1, true);
    v.setUint16(34, 8, true);
    wStr(36, "data");
    v.setUint32(40, numSamples, true);
    new Uint8Array(buf, 44).fill(128);
    let bin = "";
    const bytes = new Uint8Array(buf);
    for (let i = 0; i < bytes.length; i++) bin += String.fromCharCode(bytes[i]);
    return "data:audio/wav;base64," + btoa(bin);
  }

  class SyncCastAudioEngine {
    constructor(callbacks = {}) {
      this.cb = callbacks;
      this.ws = null;
      this.audioCtx = null;
      this.gainNode = null;
      this.bassFilter = null;
      this.midFilter = null;
      this.trebleFilter = null;
      this.analyser = null;
      this.keepAliveAudio = null;
      this.wakeLock = null;

      this.running = false;
      this.muted = false;
      this.volume = 1.0;
      this.baseBufferMs = 75;
      this.lipSyncMs = 0;
      this.nickname = "";
      this.pin = "";

      // Playout & PI drift controller state
      this.nextPlayTime = 0;
      this.integralErr = 0;
      this.currentRate = 1.0;
      this.lastSeq = -1;
      this.packetsDropped = 0;
      this.packetsReceived = 0;
      this.activeCodec = "IMA-ADPCM";

      // Jitter & NTP Clock Sync state
      this.lastArrivalMs = 0;
      this.lastServerTsMs = 0;
      this.jitterMs = 0;
      this.rttSamples = [];
      this.rttMs = 0;
      this.clockOffsetMs = 0;
      this.bufferMs = 0;

      this.syncTimer = null;
      this.telemetryTimer = null;
      this.reconnectTimer = null;
    }

    async start(nickname, pin) {
      this.nickname = (nickname || "").trim();
      this.pin = (pin || "").trim();
      this.running = true;

      const AudioCtx = window.AudioContext || window.webkitAudioContext;
      if (!this.audioCtx) {
        this.audioCtx = new AudioCtx({ latencyHint: "interactive", sampleRate: 48000 });
        this.bassFilter = this.audioCtx.createBiquadFilter();
        this.bassFilter.type = "lowshelf";
        this.bassFilter.frequency.value = 120;

        this.midFilter = this.audioCtx.createBiquadFilter();
        this.midFilter.type = "peaking";
        this.midFilter.frequency.value = 2600;
        this.midFilter.Q.value = 1.0;

        this.trebleFilter = this.audioCtx.createBiquadFilter();
        this.trebleFilter.type = "highshelf";
        this.trebleFilter.frequency.value = 8000;

        this.gainNode = this.audioCtx.createGain();
        this.gainNode.gain.value = this.muted ? 0 : this.volume;

        this.analyser = this.audioCtx.createAnalyser();
        this.analyser.fftSize = 256;
        this.analyser.smoothingTimeConstant = 0.72;

        this.bassFilter.connect(this.midFilter);
        this.midFilter.connect(this.trebleFilter);
        this.trebleFilter.connect(this.gainNode);
        this.gainNode.connect(this.analyser);
        this.analyser.connect(this.audioCtx.destination);
      }

      if (this.audioCtx.state === "suspended") {
        await this.audioCtx.resume();
      }

      this.startMobileKeepAlive();
      this.connectWebSocket();
    }

    stop() {
      this.running = false;
      clearInterval(this.syncTimer);
      clearInterval(this.telemetryTimer);
      clearTimeout(this.reconnectTimer);
      if (this.ws) {
        try { this.ws.close(); } catch (_) {}
        this.ws = null;
      }
      if (this.keepAliveAudio) {
        try { this.keepAliveAudio.pause(); } catch (_) {}
      }
      if (this.wakeLock) {
        try { this.wakeLock.release(); } catch (_) {}
        this.wakeLock = null;
      }
      this.nextPlayTime = 0;
      this.lastSeq = -1;
      this.emitState("stopped", "Bağlantı kesildi");
    }

    startMobileKeepAlive() {
      try {
        if (!this.keepAliveAudio) {
          this.keepAliveAudio = new Audio(createSilentWavDataUri());
          this.keepAliveAudio.loop = true;
          this.keepAliveAudio.playsInline = true;
          this.keepAliveAudio.volume = 0.01;
        }
        this.keepAliveAudio.play().catch(() => {});
      } catch (_) {}

      if ("mediaSession" in navigator) {
        try {
          navigator.mediaSession.metadata = new MediaMetadata({
            title: "SyncCast Canlı Ses Yayını",
            artist: "Çoklu Kulaklık Senkronizasyonu",
            album: "SyncCast LAN"
          });
          navigator.mediaSession.playbackState = "playing";
        } catch (_) {}
      }

      if (navigator.wakeLock && navigator.wakeLock.request) {
        navigator.wakeLock.request("screen").then(wl => { this.wakeLock = wl; }).catch(() => {});
      }
    }

    connectWebSocket() {
      if (!this.running) return;
      const proto = location.protocol === "https:" ? "wss:" : "ws:";
      const pinParam = this.pin ? `?pin=${encodeURIComponent(this.pin)}` : "";
      const url = `${proto}//${location.host}/ws/listen${pinParam}`;
      this.emitState("connecting", "Sunucuya bağlanılıyor...");

      const ws = new WebSocket(url);
      ws.binaryType = "arraybuffer";
      this.ws = ws;

      ws.onopen = () => {
        this.nextPlayTime = 0;
        this.integralErr = 0;
        this.lastSeq = -1;
        this.emitState("connected", "Canlı yayın aktif");

        if (this.nickname) {
          ws.send(JSON.stringify({ type: "hello", name: this.nickname }));
        }

        // Initial burst of 4 clock-sync pings for fast RTT/offset lock
        for (let i = 0; i < 4; i++) {
          setTimeout(() => this.sendSyncPing(), i * 160);
        }

        clearInterval(this.syncTimer);
        this.syncTimer = setInterval(() => this.sendSyncPing(), 2000);

        clearInterval(this.telemetryTimer);
        this.telemetryTimer = setInterval(() => this.sendTelemetry(), 900);
      };

      ws.onmessage = (ev) => {
        if (typeof ev.data === "string") {
          this.handleControlMessage(ev.data);
        } else {
          this.handleAudioPacket(ev.data);
        }
      };

      ws.onclose = () => {
        clearInterval(this.syncTimer);
        clearInterval(this.telemetryTimer);
        if (this.running) {
          this.emitState("reconnecting", "Yeniden bağlanılıyor...");
          clearTimeout(this.reconnectTimer);
          this.reconnectTimer = setTimeout(() => this.connectWebSocket(), 1500);
        }
      };

      ws.onerror = () => {
        try { ws.close(); } catch (_) {}
      };
    }

    sendSyncPing() {
      if (this.ws && this.ws.readyState === WebSocket.OPEN) {
        this.ws.send(JSON.stringify({ type: "sync_ping", t0: performance.now() }));
      }
    }

    handleControlMessage(raw) {
      try {
        const msg = JSON.parse(raw);
        if (msg.type === "sync_pong") {
          const t1 = performance.now();
          const rtt = Math.max(0.2, t1 - msg.t0);
          const serverMs = msg.serverUs / 1000;
          const offset = serverMs - (msg.t0 + rtt * 0.5);

          this.rttSamples.push({ rtt, offset });
          if (this.rttSamples.length > 10) this.rttSamples.shift();

          // Minimum-RTT filter (eliminates asymmetric Wi-Fi queueing spikes)
          let best = this.rttSamples[0];
          for (let i = 1; i < this.rttSamples.length; i++) {
            if (this.rttSamples[i].rtt < best.rtt) best = this.rttSamples[i];
          }
          this.rttMs = best.rtt;
          this.clockOffsetMs = best.offset;
        } else if (msg.type === "welcome") {
          if (this.cb.onWelcome) this.cb.onWelcome(msg);
        } else if (msg.type === "host_shutdown") {
          this.stop();
          this.emitState("stopped", msg.message || "Yayın kapatıldı");
          if (this.cb.onHostShutdown) this.cb.onHostShutdown(msg.message);
        }
      } catch (_) {}
    }

    handleAudioPacket(arrayBuffer) {
      if (!this.audioCtx || arrayBuffer.byteLength < 24) return;
      if (this.audioCtx.state === "suspended") {
        this.audioCtx.resume().catch(() => {});
      }

      const view = new DataView(arrayBuffer);
      const magic = view.getUint16(0, true);
      if (magic !== 0x5343) return;

      const codec = view.getUint8(3);
      const seq = view.getUint32(4, true);
      const serverTsUs = Number(view.getBigInt64(8, true));
      const sampleRate = view.getUint32(16, true);
      const frameSamples = view.getUint16(20, true);
      const flags = view.getUint16(22, true);

      // Sequence gap & RFC 3550 interarrival jitter tracking
      if (this.lastSeq >= 0) {
        const expected = (this.lastSeq + 1) >>> 0;
        if (seq !== expected && seq > expected) {
          this.packetsDropped += (seq - expected);
        }
      }
      this.lastSeq = seq;
      this.packetsReceived++;

      const nowMs = performance.now();
      const serverTsMs = serverTsUs / 1000;
      if (this.lastArrivalMs > 0) {
        const transitDiff = Math.abs((nowMs - this.lastArrivalMs) - (serverTsMs - this.lastServerTsMs));
        this.jitterMs += (transitDiff - this.jitterMs) / 16;
      }
      this.lastArrivalMs = nowMs;
      this.lastServerTsMs = serverTsMs;

      // Decode audio payload into Web Audio AudioBuffer
      const audioBuf = this.audioCtx.createBuffer(2, frameSamples, sampleRate);
      const chL = audioBuf.getChannelData(0);
      const chR = audioBuf.getChannelData(1);

      if (codec === 1) {
        this.activeCodec = "IMA-ADPCM (4:1)";
        decodeImaAdpcmStereo(view, 24, frameSamples, chL, chR);
      } else if (codec === 2) {
        this.activeCodec = "PCM16 (Kayıpsız)";
        decodePcm16Stereo(view, 24, frameSamples, chL, chR);
      } else {
        return;
      }

      // Compute desired playout buffer = base profile + adaptive jitter guard + user lip-sync offset
      const jitterGuard = Math.min(60, this.jitterMs * 2.2);
      const desiredTargetMs = Math.max(25, this.baseBufferMs + jitterGuard + this.lipSyncMs);

      const nowAudio = this.audioCtx.currentTime;
      const chunkDur = frameSamples / sampleRate;

      if (this.nextPlayTime <= nowAudio + 0.004) {
        // Initial prefill or underrun recovery
        this.nextPlayTime = nowAudio + desiredTargetMs / 1000;
        this.integralErr = 0;
        this.currentRate = 1.0;
      } else {
        const bufferedMs = (this.nextPlayTime - nowAudio) * 1000;
        const errMs = bufferedMs - desiredTargetMs;

        if (Math.abs(errMs) > 190) {
          // Large jump (user dragged lip-sync slider rapidly or OS resumed tab)
          this.nextPlayTime = nowAudio + desiredTargetMs / 1000;
          this.integralErr = 0;
          this.currentRate = 1.0;
        } else {
          // PI feedback rate controller: imperceptible ±0.8% rate trim eliminates drift & clicks
          this.integralErr = Math.max(-30, Math.min(30, this.integralErr + errMs * 0.0012));
          const adj = 1.0 + errMs * 0.00008 + this.integralErr * 0.00003;
          this.currentRate = Math.max(0.992, Math.min(1.008, adj));
        }
      }

      const src = this.audioCtx.createBufferSource();
      src.buffer = audioBuf;
      src.playbackRate.value = this.currentRate;
      src.connect(this.bassFilter);
      src.start(this.nextPlayTime);

      this.nextPlayTime += chunkDur / this.currentRate;
      this.bufferMs = Math.max(0, (this.nextPlayTime - nowAudio) * 1000);

      if ((flags & 1) && this.cb.onSyncPulse) {
        this.cb.onSyncPulse();
      }
    }

    sendTelemetry() {
      const stats = this.getStats();
      if (this.cb.onStats) this.cb.onStats(stats);
      if (this.ws && this.ws.readyState === WebSocket.OPEN) {
        this.ws.send(JSON.stringify({
          type: "telemetry",
          rttMs: stats.rttMs,
          jitterMs: stats.jitterMs,
          bufferMs: stats.bufferMs,
          targetBufferMs: stats.targetBufferMs,
          driftPpm: stats.driftPpm,
          lipSyncMs: stats.lipSyncMs,
          dropped: stats.dropped
        }));
      }
    }

    getStats() {
      const jitterGuard = Math.min(60, this.jitterMs * 2.2);
      const targetBufferMs = Math.max(25, this.baseBufferMs + jitterGuard + this.lipSyncMs);
      return {
        rttMs: Number(this.rttMs.toFixed(1)),
        jitterMs: Number(this.jitterMs.toFixed(1)),
        bufferMs: Number(this.bufferMs.toFixed(1)),
        targetBufferMs: Number(targetBufferMs.toFixed(1)),
        driftPpm: Math.round((this.currentRate - 1.0) * 1_000_000),
        playbackRate: this.currentRate,
        lipSyncMs: this.lipSyncMs,
        dropped: this.packetsDropped,
        received: this.packetsReceived,
        codec: this.activeCodec
      };
    }

    setVolume(vol) {
      this.volume = Math.max(0, Math.min(2.0, vol));
      if (this.gainNode && !this.muted) {
        this.gainNode.gain.setTargetAtTime(this.volume, this.audioCtx.currentTime, 0.015);
      }
    }

    setMuted(muted) {
      this.muted = !!muted;
      if (this.gainNode) {
        this.gainNode.gain.setTargetAtTime(this.muted ? 0 : this.volume, this.audioCtx.currentTime, 0.015);
      }
    }

    setLipSyncMs(ms) {
      this.lipSyncMs = Math.max(-200, Math.min(350, ms));
    }

    setBufferProfile(ms) {
      this.baseBufferMs = Math.max(35, Math.min(200, ms));
    }

    setNickname(name) {
      this.nickname = (name || "").trim();
      if (this.ws && this.ws.readyState === WebSocket.OPEN && this.nickname) {
        this.ws.send(JSON.stringify({ type: "hello", name: this.nickname }));
      }
    }

    setEqPreset(preset) {
      if (!this.bassFilter || !this.midFilter || !this.trebleFilter) return;
      const t = this.audioCtx.currentTime;
      const presets = {
        flat:    [0, 0, 0],
        cinema:  [2.5, 4.5, 1.5], // Voice clarity + light warmth
        bass:    [7.5, -1.0, 1.0],
        night:   [-4.0, 3.0, -2.0]
      };
      const [b, m, tr] = presets[preset] || presets.flat;
      this.bassFilter.gain.setTargetAtTime(b, t, 0.03);
      this.midFilter.gain.setTargetAtTime(m, t, 0.03);
      this.trebleFilter.gain.setTargetAtTime(tr, t, 0.03);
    }

    getSpectrumData(destUint8) {
      if (!this.analyser) return false;
      this.analyser.getByteFrequencyData(destUint8);
      return true;
    }

    emitState(state, message) {
      if (this.cb.onState) this.cb.onState(state, message);
    }
  }

  global.SyncCastAudioEngine = SyncCastAudioEngine;
  global.SyncCastAdpcmDecoder = { decodeImaAdpcmStereo, decodePcm16Stereo };
})(typeof window !== "undefined" ? window : globalThis);
