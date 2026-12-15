/**
 * Offline ISO/IEC 18004 QR Code Generator (Byte Mode, ECC Level M, Versions 1..6).
 * Zero external dependencies — engineered for offline library Wi-Fi / Hotspot deployments.
 */
(function (global) {
  "use strict";

  // ISO/IEC 18004 Table 9 — ECC Level M specs for Versions 1..6
  const VERSIONS = [
    null,
    { ver: 1, size: 21, totalCw: 26,  ecPerBlock: 10, blocks: 1, dataPerBlock: 16, align: [] },
    { ver: 2, size: 25, totalCw: 44,  ecPerBlock: 16, blocks: 1, dataPerBlock: 28, align: [6, 18] },
    { ver: 3, size: 29, totalCw: 70,  ecPerBlock: 26, blocks: 1, dataPerBlock: 44, align: [6, 22] },
    { ver: 4, size: 33, totalCw: 100, ecPerBlock: 18, blocks: 2, dataPerBlock: 32, align: [6, 26] },
    { ver: 5, size: 37, totalCw: 134, ecPerBlock: 24, blocks: 2, dataPerBlock: 43, align: [6, 30] },
    { ver: 6, size: 41, totalCw: 172, ecPerBlock: 16, blocks: 4, dataPerBlock: 27, align: [6, 34] }
  ];

  // GF(256) with primitive polynomial x^8 + x^4 + x^3 + x^2 + 1 (0x11D)
  const GF_EXP = new Uint8Array(512);
  const GF_LOG = new Uint8Array(256);
  (function initGalois() {
    let x = 1;
    for (let i = 0; i < 255; i++) {
      GF_EXP[i] = x;
      GF_LOG[x] = i;
      x <<= 1;
      if (x & 0x100) x ^= 0x11D;
    }
    for (let i = 255; i < 512; i++) GF_EXP[i] = GF_EXP[i - 255];
  })();

  function gfMul(a, b) {
    if (a === 0 || b === 0) return 0;
    return GF_EXP[GF_LOG[a] + GF_LOG[b]];
  }

  function rsGeneratorPoly(degree) {
    let poly = [1];
    for (let i = 0; i < degree; i++) {
      const next = new Array(poly.length + 1).fill(0);
      const factor = GF_EXP[i];
      for (let j = 0; j < poly.length; j++) {
        next[j] ^= poly[j];
        next[j + 1] ^= gfMul(poly[j], factor);
      }
      poly = next;
    }
    return poly;
  }

  function rsComputeRemainder(data, ecLen) {
    const gen = rsGeneratorPoly(ecLen);
    const rem = new Uint8Array(ecLen);
    for (let i = 0; i < data.length; i++) {
      const factor = data[i] ^ rem[0];
      for (let j = 0; j < ecLen - 1; j++) rem[j] = rem[j + 1];
      rem[ecLen - 1] = 0;
      if (factor !== 0) {
        for (let j = 0; j < ecLen; j++) {
          rem[j] ^= gfMul(gen[j + 1], factor);
        }
      }
    }
    return rem;
  }

  function utf8Bytes(str) {
    if (typeof TextEncoder !== "undefined") {
      return Array.from(new TextEncoder().encode(str));
    }
    const out = [];
    for (let i = 0; i < str.length; i++) out.push(str.charCodeAt(i) & 0xFF);
    return out;
  }

  function pickVersion(byteLen) {
    const totalBitsNeeded = 4 + 8 + byteLen * 8;
    for (let v = 1; v < VERSIONS.length; v++) {
      const capBits = VERSIONS[v].blocks * VERSIONS[v].dataPerBlock * 8;
      if (totalBitsNeeded <= capBits) return VERSIONS[v];
    }
    throw new Error("QR URL exceeds Version 6 Level M capacity");
  }

  function buildCodewords(bytes, spec) {
    const totalDataCw = spec.blocks * spec.dataPerBlock;
    const totalDataBits = totalDataCw * 8;
    const bits = [];

    function pushBits(val, len) {
      for (let i = len - 1; i >= 0; i--) bits.push((val >>> i) & 1);
    }

    pushBits(0b0100, 4); // Byte mode
    pushBits(bytes.length, 8);
    for (let i = 0; i < bytes.length; i++) pushBits(bytes[i], 8);

    // Terminator (up to 4 zero bits)
    const term = Math.min(4, totalDataBits - bits.length);
    for (let i = 0; i < term; i++) bits.push(0);

    // Pad to byte boundary
    while (bits.length % 8 !== 0) bits.push(0);

    const dataCw = [];
    for (let i = 0; i < bits.length; i += 8) {
      let b = 0;
      for (let j = 0; j < 8; j++) b = (b << 1) | bits[i + j];
      dataCw.push(b);
    }

    // Pad codewords 0xEC, 0x11
    const pads = [0xEC, 0x11];
    let p = 0;
    while (dataCw.length < totalDataCw) {
      dataCw.push(pads[p++ & 1]);
    }

    // Split into blocks & compute Reed-Solomon EC codewords
    const dataBlocks = [];
    const ecBlocks = [];
    for (let b = 0; b < spec.blocks; b++) {
      const start = b * spec.dataPerBlock;
      const blk = dataCw.slice(start, start + spec.dataPerBlock);
      dataBlocks.push(blk);
      ecBlocks.push(rsComputeRemainder(blk, spec.ecPerBlock));
    }

    // Interleave data codewords, then EC codewords
    const finalCw = [];
    for (let i = 0; i < spec.dataPerBlock; i++) {
      for (let b = 0; b < spec.blocks; b++) finalCw.push(dataBlocks[b][i]);
    }
    for (let i = 0; i < spec.ecPerBlock; i++) {
      for (let b = 0; b < spec.blocks; b++) finalCw.push(ecBlocks[b][i]);
    }
    return finalCw;
  }

  function makeMatrix(size) {
    const m = new Array(size);
    const isFunc = new Array(size);
    for (let r = 0; r < size; r++) {
      m[r] = new Uint8Array(size);
      isFunc[r] = new Uint8Array(size);
    }
    return { m, isFunc, size };
  }

  function setFunc(ctx, r, c, val) {
    if (r < 0 || c < 0 || r >= ctx.size || c >= ctx.size) return;
    ctx.m[r][c] = val ? 1 : 0;
    ctx.isFunc[r][c] = 1;
  }

  function drawFinder(ctx, top, left) {
    for (let dr = -1; dr <= 7; dr++) {
      for (let dc = -1; dc <= 7; dc++) {
        const r = top + dr;
        const c = left + dc;
        if (r < 0 || c < 0 || r >= ctx.size || c >= ctx.size) continue;
        const inOuter = dr >= 0 && dr <= 6 && dc >= 0 && dc <= 6;
        const isBorder = dr === 0 || dr === 6 || dc === 0 || dc === 6;
        const isCenter = dr >= 2 && dr <= 4 && dc >= 2 && dc <= 4;
        setFunc(ctx, r, c, inOuter && (isBorder || isCenter) ? 1 : 0);
      }
    }
  }

  function drawAlignment(ctx, cr, cc) {
    for (let dr = -2; dr <= 2; dr++) {
      for (let dc = -2; dc <= 2; dc++) {
        const dist = Math.max(Math.abs(dr), Math.abs(dc));
        setFunc(ctx, cr + dr, cc + dc, dist !== 1 ? 1 : 0);
      }
    }
  }

  function drawFunctionPatterns(ctx, spec) {
    const s = ctx.size;
    drawFinder(ctx, 0, 0);
    drawFinder(ctx, 0, s - 7);
    drawFinder(ctx, s - 7, 0);

    // Timing patterns
    for (let i = 8; i < s - 8; i++) {
      setFunc(ctx, 6, i, (i & 1) === 0 ? 1 : 0);
      setFunc(ctx, i, 6, (i & 1) === 0 ? 1 : 0);
    }

    // Alignment patterns
    for (let i = 0; i < spec.align.length; i++) {
      for (let j = 0; j < spec.align.length; j++) {
        const r = spec.align[i];
        const c = spec.align[j];
        if ((r === 6 && c === 6) || (r === 6 && c === s - 7) || (r === s - 7 && c === 6)) continue;
        drawAlignment(ctx, r, c);
      }
    }

    // Reserve format info cells & fixed dark module
    for (let i = 0; i <= 8; i++) {
      if (i !== 6) {
        setFunc(ctx, 8, i, 0);
        setFunc(ctx, i, 8, 0);
      }
    }
    for (let i = s - 8; i < s; i++) {
      setFunc(ctx, 8, i, 0);
      setFunc(ctx, i, 8, 0);
    }
    setFunc(ctx, s - 8, 8, 1); // Always-dark module
  }

  function placeDataBits(ctx, codewords) {
    const s = ctx.size;
    let bitIdx = 0;
    const totalBits = codewords.length * 8;
    let upward = true;

    for (let right = s - 1; right >= 1; right -= 2) {
      if (right === 6) right = 5; // Skip vertical timing column
      for (let step = 0; step < s; step++) {
        const r = upward ? (s - 1 - step) : step;
        for (let dx = 0; dx < 2; dx++) {
          const c = right - dx;
          if (ctx.isFunc[r][c]) continue;
          let bit = 0;
          if (bitIdx < totalBits) {
            const cw = codewords[bitIdx >>> 3];
            bit = (cw >>> (7 - (bitIdx & 7))) & 1;
            bitIdx++;
          }
          ctx.m[r][c] = bit;
        }
      }
      upward = !upward;
    }
  }

  function maskBit(mask, r, c) {
    switch (mask) {
      case 0: return ((r + c) % 2) === 0;
      case 1: return (r % 2) === 0;
      case 2: return (c % 3) === 0;
      case 3: return ((r + c) % 3) === 0;
      case 4: return ((Math.floor(r / 2) + Math.floor(c / 3)) % 2) === 0;
      case 5: return ((r * c) % 2 + (r * c) % 3) === 0;
      case 6: return (((r * c) % 2 + (r * c) % 3) % 2) === 0;
      case 7: return (((r + c) % 2 + (r * c) % 3) % 2) === 0;
      default: return false;
    }
  }

  function computeFormatBits(eccLevelBits, mask) {
    const data = (eccLevelBits << 3) | mask;
    let rem = data << 10;
    for (let i = 14; i >= 10; i--) {
      if ((rem >>> i) & 1) rem ^= (0x537 << (i - 10));
    }
    return ((data << 10) | rem) ^ 0x5412;
  }

  function writeFormatInfo(ctx, mask) {
    // ECC Level M indicator is 0b00
    const bits = computeFormatBits(0b00, mask);
    const s = ctx.size;

    // Copy 1 (top-left): bits 14..0
    const coords1 = [
      [8, 0], [8, 1], [8, 2], [8, 3], [8, 4], [8, 5], [8, 7], [8, 8],
      [7, 8], [5, 8], [4, 8], [3, 8], [2, 8], [1, 8], [0, 8]
    ];
    for (let i = 0; i < 15; i++) {
      const bit = (bits >>> (14 - i)) & 1;
      ctx.m[coords1[i][0]][coords1[i][1]] = bit;
    }

    // Copy 2 (bottom-left & top-right): bits 14..8 bottom-left vertical, bits 7..0 top-right horizontal
    for (let i = 0; i < 7; i++) {
      ctx.m[s - 1 - i][8] = (bits >>> (14 - i)) & 1;
    }
    for (let i = 0; i < 8; i++) {
      ctx.m[8][s - 8 + i] = (bits >>> (7 - i)) & 1;
    }
    ctx.m[s - 8][8] = 1;
  }

  function evaluatePenalty(m, s) {
    let penalty = 0;
    // Rule 1: adjacent modules in row/col of same color
    for (let r = 0; r < s; r++) {
      let runLen = 1;
      for (let c = 1; c < s; c++) {
        if (m[r][c] === m[r][c - 1]) {
          runLen++;
          if (runLen === 5) penalty += 3;
          else if (runLen > 5) penalty += 1;
        } else {
          runLen = 1;
        }
      }
    }
    for (let c = 0; c < s; c++) {
      let runLen = 1;
      for (let r = 1; r < s; r++) {
        if (m[r][c] === m[r - 1][c]) {
          runLen++;
          if (runLen === 5) penalty += 3;
          else if (runLen > 5) penalty += 1;
        } else {
          runLen = 1;
        }
      }
    }
    // Rule 2: 2x2 blocks of same color
    for (let r = 0; r < s - 1; r++) {
      for (let c = 0; c < s - 1; c++) {
        const v = m[r][c];
        if (v === m[r][c + 1] && v === m[r + 1][c] && v === m[r + 1][c + 1]) penalty += 3;
      }
    }
    // Rule 4: dark ratio balance
    let dark = 0;
    for (let r = 0; r < s; r++) for (let c = 0; c < s; c++) dark += m[r][c];
    const ratio = (dark * 100) / (s * s);
    penalty += Math.floor(Math.abs(ratio - 50) / 5) * 10;
    return penalty;
  }

  function encodeQr(text) {
    const bytes = utf8Bytes(text);
    const spec = pickVersion(bytes.length);
    const cw = buildCodewords(bytes, spec);
    const base = makeMatrix(spec.size);
    drawFunctionPatterns(base, spec);
    placeDataBits(base, cw);

    let bestMask = 0;
    let bestScore = Infinity;
    let bestMatrix = null;

    for (let mask = 0; mask < 8; mask++) {
      const candidate = {
        size: base.size,
        isFunc: base.isFunc,
        m: base.m.map(row => new Uint8Array(row))
      };
      for (let r = 0; r < base.size; r++) {
        for (let c = 0; c < base.size; c++) {
          if (!base.isFunc[r][c] && maskBit(mask, r, c)) {
            candidate.m[r][c] ^= 1;
          }
        }
      }
      writeFormatInfo(candidate, mask);
      const score = evaluatePenalty(candidate.m, base.size);
      if (score < bestScore) {
        bestScore = score;
        bestMask = mask;
        bestMatrix = candidate.m;
      }
    }

    return { version: spec.ver, size: spec.size, mask: bestMask, modules: bestMatrix };
  }

  function renderSvg(text) {
    const qr = encodeQr(text);
    const quiet = 3;
    const dim = qr.size + quiet * 2;
    let d = "";
    for (let r = 0; r < qr.size; r++) {
      for (let c = 0; c < qr.size; c++) {
        if (qr.modules[r][c]) {
          d += `M${c + quiet},${r + quiet}h1v1h-1z`;
        }
      }
    }
    return `<svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 ${dim} ${dim}" shape-rendering="crispEdges">` +
           `<rect width="100%" height="100%" fill="#ffffff"/>` +
           `<path d="${d}" fill="#090d14"/></svg>`;
  }

  global.SyncCastQR = { encodeQr, renderSvg };
})(typeof window !== "undefined" ? window : globalThis);
