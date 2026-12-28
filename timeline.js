const MIN_GAP = 0.2;

export function formatTimecode(seconds) {
  if (!Number.isFinite(seconds) || seconds < 0) seconds = 0;
  const mins = Math.floor(seconds / 60);
  const secs = Math.floor(seconds % 60);
  const tenths = Math.floor((seconds % 1) * 10);
  return `${String(mins).padStart(2, '0')}:${String(secs).padStart(2, '0')}.${tenths}`;
}

function formatRulerLabel(t, step) {
  if (step < 1) return `${t.toFixed(1)}s`;
  const mins = Math.floor(t / 60);
  const secs = Math.round(t % 60);
  return `${mins}:${String(secs).padStart(2, '0')}`;
}

function chooseStep(duration) {
  const steps = [0.2, 0.5, 1, 2, 5, 10, 15, 30, 60, 120, 300, 600, 1800];
  for (const s of steps) {
    if (duration / s <= 14) return s;
  }
  return 3600;
}

function seekVideoElement(vid, time, timeoutMs = 1500) {
  return new Promise((resolve) => {
    let settled = false;
    const finish = () => {
      if (settled) return;
      settled = true;
      vid.removeEventListener('seeked', finish);
      clearTimeout(timer);
      resolve();
    };
    const timer = setTimeout(finish, timeoutMs);
    vid.addEventListener('seeked', finish);
    try {
      vid.currentTime = time;
    } catch {
      finish();
    }
  });
}

export function createTimeline({ onSeek, onTrimChange, onDragStart, onDragEnd }) {
  const tracksArea = document.getElementById('tracksArea');
  const timeRuler = document.getElementById('timeRuler');
  const filmstrip = document.getElementById('filmstrip');
  const trackPlaceholder = document.getElementById('trackPlaceholder');
  const audioTrack = document.getElementById('audioTrack');
  const waveformCanvas = document.getElementById('waveformCanvas');
  const audioEmptyMsg = document.getElementById('audioEmptyMsg');
  const dimLeft = document.getElementById('dimLeft');
  const dimRight = document.getElementById('dimRight');
  const selectionFrame = document.getElementById('selectionFrame');
  const handleLeft = document.getElementById('handleLeft');
  const handleRight = document.getElementById('handleRight');
  const playheadLine = document.getElementById('playheadLine');
  const timelineLoading = document.getElementById('timelineLoading');
  const resetTrimBtn = document.getElementById('resetTrimBtn');

  const t = {
    enabled: false,
    duration: 0,
    trimIn: 0,
    trimOut: 0,
    currentTime: 0,
    peaks: null,
    hasAudio: true,
    generation: 0,
    drag: null,
  };

  function timeFromClientX(clientX) {
    const rect = tracksArea.getBoundingClientRect();
    const ratio = Math.min(1, Math.max(0, (clientX - rect.left) / rect.width));
    return ratio * t.duration;
  }

  function renderPositions() {
    if (t.duration <= 0) {
      dimLeft.style.width = '0%';
      dimRight.style.width = '0%';
      selectionFrame.style.left = '0%';
      selectionFrame.style.width = '100%';
      playheadLine.style.left = '0%';
      return;
    }

    const inPct = (t.trimIn / t.duration) * 100;
    const outPct = (t.trimOut / t.duration) * 100;
    const playPct = (Math.min(t.duration, Math.max(0, t.currentTime)) / t.duration) * 100;

    dimLeft.style.width = `${inPct}%`;
    dimRight.style.width = `${100 - outPct}%`;
    selectionFrame.style.left = `${inPct}%`;
    selectionFrame.style.width = `${Math.max(0, outPct - inPct)}%`;
    playheadLine.style.left = `${playPct}%`;

    handleLeft.setAttribute('aria-valuenow', t.trimIn.toFixed(1));
    handleRight.setAttribute('aria-valuenow', t.trimOut.toFixed(1));
    handleLeft.setAttribute('aria-valuetext', formatTimecode(t.trimIn));
    handleRight.setAttribute('aria-valuetext', formatTimecode(t.trimOut));

    if (t.peaks) drawWaveform();
  }

  function setTrim(inVal, outVal, emit = false) {
    if (t.duration <= 0) return;
    const clampedIn = Math.min(Math.max(0, inVal), Math.max(0, t.duration - MIN_GAP));
    const clampedOut = Math.min(Math.max(clampedIn + MIN_GAP, outVal), t.duration);
    t.trimIn = clampedIn;
    t.trimOut = clampedOut;
    renderPositions();
    if (emit) onTrimChange?.(t.trimIn, t.trimOut);
  }

  function setPlayhead(time) {
    t.currentTime = Number.isFinite(time) ? time : 0;
    if (t.duration > 0) {
      const pct = (Math.min(t.duration, Math.max(0, t.currentTime)) / t.duration) * 100;
      playheadLine.style.left = `${pct}%`;
    }
  }

  function renderRuler() {
    timeRuler.innerHTML = '';
    if (t.duration <= 0) return;
    const step = chooseStep(t.duration);
    const decimals = step < 1 ? 1 : 0;
    for (let val = 0; val <= t.duration + 1e-6; val += step) {
      const rounded = Number(val.toFixed(decimals));
      if (rounded > t.duration) break;
      const tick = document.createElement('div');
      tick.className = 'tick';
      if (rounded === 0) tick.classList.add('first');
      const span = document.createElement('span');
      span.textContent = formatRulerLabel(rounded, step);
      tick.appendChild(span);
      tick.style.left = `${(rounded / t.duration) * 100}%`;
      timeRuler.appendChild(tick);
    }
  }

  function drawWaveform() {
    const ctx = waveformCanvas.getContext('2d');
    const dpr = window.devicePixelRatio || 1;
    const w = audioTrack.clientWidth;
    const h = audioTrack.clientHeight;
    if (!w || !h) return;

    if (waveformCanvas.width !== Math.round(w * dpr) || waveformCanvas.height !== Math.round(h * dpr)) {
      waveformCanvas.width = Math.round(w * dpr);
      waveformCanvas.height = Math.round(h * dpr);
    }

    ctx.setTransform(dpr, 0, 0, dpr, 0, 0);
    ctx.clearRect(0, 0, w, h);

    if (!t.peaks || t.duration <= 0) return;

    const barSlot = 3;
    const barWidth = 2;
    const count = Math.max(1, Math.floor(w / barSlot));
    const mid = h / 2;
    const maxBarH = h - 8;

    for (let i = 0; i < count; i++) {
      const x = i * barSlot + (barSlot - barWidth) / 2;
      const timeAtBar = (x / w) * t.duration;
      const peakIndex = Math.min(t.peaks.length - 1, Math.floor((x / w) * t.peaks.length));
      const amp = Math.max(0.03, Math.min(1, t.peaks[peakIndex]));
      const barH = Math.max(2, amp * maxBarH);
      const inSelection = timeAtBar >= t.trimIn && timeAtBar <= t.trimOut;

      ctx.fillStyle = inSelection ? 'rgba(232, 72, 42, 0.78)' : '#CFCDC5';
      ctx.beginPath();
      ctx.roundRect(x, mid - barH / 2, barWidth, barH, 1);
      ctx.fill();
    }
  }

  async function buildThumbnails(file, objectUrl, duration, generation) {
    const width = tracksArea.clientWidth || 900;
    const count = Math.max(6, Math.min(24, Math.round(width / 88)));

    const vid = document.createElement('video');
    vid.muted = true;
    vid.playsInline = true;
    vid.preload = 'auto';
    vid.style.cssText = 'position:fixed;left:-10000px;top:0;width:320px;height:180px;opacity:0;pointer-events:none;';
    document.body.appendChild(vid);

    try {
      vid.src = objectUrl;
      await new Promise((resolve, reject) => {
        const timer = setTimeout(resolve, 5000);
        vid.onloadeddata = () => { clearTimeout(timer); resolve(); };
        vid.onerror = () => { clearTimeout(timer); reject(new Error('metadata')); };
        vid.load();
      });

      if (generation !== t.generation) return;

      filmstrip.innerHTML = '';
      trackPlaceholder.classList.add('hidden');

      const vw = vid.videoWidth || 16;
      const vh = vid.videoHeight || 9;
      const canvas = document.createElement('canvas');
      const targetRatio = 16 / 9;
      canvas.width = 192;
      canvas.height = Math.round(192 / targetRatio);
      const ctx = canvas.getContext('2d');

      for (let i = 0; i < count; i++) {
        if (generation !== t.generation) return;
        timelineLoading.textContent = `Cargando miniaturas (${i + 1}/${count})…`;

        const time = Math.min(duration - 0.05, ((i + 0.5) / count) * duration);
        await seekVideoElement(vid, Math.max(0, time));
        if (generation !== t.generation) return;

        // Cover-crop preserving aspect ratio
        const srcRatio = vw / vh;
        let sx = 0, sy = 0, sw = vw, sh = vh;
        if (srcRatio > targetRatio) {
          sw = vh * targetRatio;
          sx = (vw - sw) / 2;
        } else {
          sh = vw / targetRatio;
          sy = (vh - sh) / 2;
        }
        ctx.drawImage(vid, sx, sy, sw, sh, 0, 0, canvas.width, canvas.height);

        const img = document.createElement('img');
        img.alt = '';
        img.src = canvas.toDataURL('image/jpeg', 0.7);
        filmstrip.appendChild(img);
      }
    } catch {
      // Fallback: simple clean placeholder blocks so UI never breaks
      if (generation === t.generation && !filmstrip.children.length) {
        for (let i = 0; i < count; i++) {
          const ph = document.createElement('div');
          ph.style.cssText = 'flex:1;background:#2A2B31;border-radius:3px;';
          filmstrip.appendChild(ph);
        }
      }
    } finally {
      vid.removeAttribute('src');
      vid.load();
      vid.remove();
      if (generation === t.generation) timelineLoading.textContent = '';
    }
  }

  async function buildWaveform(file, generation) {
    try {
      // Avoid decoding massive files in memory; fallback gracefully
      if (file.size > 350 * 1024 * 1024) {
        t.peaks = null;
        audioEmptyMsg.textContent = 'Archivo grande: vista de onda simplificada';
        return;
      }

      audioEmptyMsg.textContent = '';
      const arrayBuffer = await file.arrayBuffer();
      if (generation !== t.generation) return;

      const AudioCtx = window.AudioContext || window.webkitAudioContext;
      const ctx = new AudioCtx();
      let audioBuffer;
      try {
        audioBuffer = await ctx.decodeAudioData(arrayBuffer);
      } finally {
        ctx.close().catch(() => {});
      }

      if (generation !== t.generation) return;

      const buckets = 360;
      const peaks = new Float32Array(buckets);
      const length = audioBuffer.length;
      const numChannels = audioBuffer.numberOfChannels;
      const channels = [];
      for (let c = 0; c < numChannels; c++) channels.push(audioBuffer.getChannelData(c));

      for (let b = 0; b < buckets; b++) {
        const start = Math.floor((b / buckets) * length);
        const end = Math.floor(((b + 1) / buckets) * length);
        let max = 0;
        const stride = Math.max(1, Math.floor((end - start) / 200));
        for (let i = start; i < end; i += stride) {
          for (let c = 0; c < channels.length; c++) {
            const v = Math.abs(channels[c][i]);
            if (v > max) max = v;
          }
        }
        peaks[b] = max;
      }

      let globalMax = 0;
      for (let i = 0; i < peaks.length; i++) if (peaks[i] > globalMax) globalMax = peaks[i];

      if (globalMax < 0.001) {
        t.peaks = null;
        t.hasAudio = false;
        audioEmptyMsg.textContent = 'Sin pista de audio';
        drawWaveform();
        return;
      }

      // Gentle normalization for visual clarity
      const scale = 1 / Math.min(1, globalMax * 1.6);
      for (let i = 0; i < peaks.length; i++) peaks[i] = Math.min(1, peaks[i] * scale);

      t.peaks = peaks;
      t.hasAudio = true;
      audioEmptyMsg.textContent = '';
      drawWaveform();
    } catch {
      if (generation !== t.generation) return;
      t.peaks = null;
      audioEmptyMsg.textContent = 'Vista de audio no disponible para este formato';
      drawWaveform();
    }
  }

  // Pointer interactions: handles & playhead scrubbing
  tracksArea.addEventListener('pointerdown', (e) => {
    if (!t.enabled || t.duration <= 0) return;
    if (e.button !== undefined && e.button !== 0) return;

    const leftHandle = e.target.closest('#handleLeft');
    const rightHandle = e.target.closest('#handleRight');

    let mode = 'playhead';
    if (leftHandle) mode = 'in';
    else if (rightHandle) mode = 'out';

    e.preventDefault();
    try { tracksArea.setPointerCapture(e.pointerId); } catch {}
    t.drag = { mode, pointerId: e.pointerId };

    if (mode === 'in') handleLeft.classList.add('dragging');
    if (mode === 'out') handleRight.classList.add('dragging');

    onDragStart?.(mode);
    applyDrag(e.clientX);
  });

  function applyDrag(clientX) {
    if (!t.drag) return;
    const time = timeFromClientX(clientX);

    if (t.drag.mode === 'in') {
      setTrim(Math.min(time, t.trimOut - MIN_GAP), t.trimOut, true);
    } else if (t.drag.mode === 'out') {
      setTrim(t.trimIn, Math.max(time, t.trimIn + MIN_GAP), true);
    } else {
      const clamped = Math.min(t.duration, Math.max(0, time));
      setPlayhead(clamped);
      onSeek?.(clamped);
    }
  }

  tracksArea.addEventListener('pointermove', (e) => {
    if (!t.drag || e.pointerId !== t.drag.pointerId) return;
    applyDrag(e.clientX);
  });

  const endDrag = (e) => {
    if (!t.drag || e.pointerId !== t.drag.pointerId) return;
    try { tracksArea.releasePointerCapture(e.pointerId); } catch {}
    t.drag = null;
    handleLeft.classList.remove('dragging');
    handleRight.classList.remove('dragging');
    onDragEnd?.();
  };
  tracksArea.addEventListener('pointerup', endDrag);
  tracksArea.addEventListener('pointercancel', endDrag);

  // Keyboard support directly on handles
  handleLeft.addEventListener('keydown', (e) => {
    if (!t.enabled) return;
    const step = e.shiftKey ? 1 : 0.1;
    if (e.key === 'ArrowLeft' || e.key === 'ArrowRight') {
      e.preventDefault();
      e.stopPropagation();
      const delta = e.key === 'ArrowLeft' ? -step : step;
      setTrim(t.trimIn + delta, t.trimOut, true);
      onSeek?.(t.trimIn);
    }
  });
  handleRight.addEventListener('keydown', (e) => {
    if (!t.enabled) return;
    const step = e.shiftKey ? 1 : 0.1;
    if (e.key === 'ArrowLeft' || e.key === 'ArrowRight') {
      e.preventDefault();
      e.stopPropagation();
      const delta = e.key === 'ArrowLeft' ? -step : step;
      setTrim(t.trimIn, t.trimOut + delta, true);
      onSeek?.(t.trimOut);
    }
  });

  let resizeTimer = null;
  window.addEventListener('resize', () => {
    clearTimeout(resizeTimer);
    resizeTimer = setTimeout(() => drawWaveform(), 100);
  });

  resetTrimBtn.addEventListener('click', () => {
    if (!t.enabled || t.duration <= 0) return;
    setTrim(0, t.duration, true);
  });

  return {
    setEnabled(enabled) {
      t.enabled = enabled;
      tracksArea.classList.toggle('disabled', !enabled);
      resetTrimBtn.disabled = !enabled;
      renderPositions();
    },
    setMedia({ duration, file, objectUrl }) {
      t.generation += 1;
      const gen = t.generation;
      t.duration = duration;
      t.trimIn = 0;
      t.trimOut = duration;
      t.currentTime = 0;
      t.peaks = null;
      t.hasAudio = true;

      filmstrip.innerHTML = '';
      trackPlaceholder.classList.remove('hidden');
      trackPlaceholder.textContent = 'Generando miniaturas…';
      audioEmptyMsg.textContent = '';

      renderRuler();
      renderPositions();

      buildThumbnails(file, objectUrl, duration, gen);
      buildWaveform(file, gen);
    },
    clear() {
      t.generation += 1;
      t.duration = 0;
      t.trimIn = 0;
      t.trimOut = 0;
      t.currentTime = 0;
      t.peaks = null;
      t.drag = null;
      filmstrip.innerHTML = '';
      trackPlaceholder.textContent = 'Carga un video para ver sus fotogramas y audio';
      trackPlaceholder.classList.remove('hidden');
      audioEmptyMsg.textContent = '';
      timeRuler.innerHTML = '';
      timelineLoading.textContent = '';
      const ctx = waveformCanvas.getContext('2d');
      ctx.clearRect(0, 0, waveformCanvas.width, waveformCanvas.height);
      renderPositions();
      this.setEnabled(false);
    },
    setTrim(inVal, outVal) {
      setTrim(inVal, outVal, false);
    },
    setPlayhead(time) {
      setPlayhead(time);
    },
    isDragging() {
      return t.drag !== null;
    },
    getTrim() {
      return { trimIn: t.trimIn, trimOut: t.trimOut };
    },
  };
}
