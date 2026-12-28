import { FFmpeg } from './vendor/ffmpeg/index.js';
import { fetchFile } from './vendor/util/index.js';
import { createTimeline, formatTimecode } from './timeline.js';

const $ = (id) => document.getElementById(id);

const video = $('video');
const fileInput = $('fileInput');
const emptyState = $('emptyState');
const playBtn = $('playBtn');
const playIcon = $('playIcon');
const seek = $('seek');
const timeNow = $('timeNow');
const timeTotal = $('timeTotal');
const projectName = $('projectName');
const metaDuration = $('metaDuration');
const metaSize = $('metaSize');
const statusPill = $('statusPill');

const inLabel = $('inLabel');
const outLabel = $('outLabel');
const durLabel = $('durLabel');
const setInBtn = $('setInBtn');
const setOutBtn = $('setOutBtn');

const volume = $('volume');
const volumeLabel = $('volumeLabel');
const formatSelect = $('format');
const exportBtn = $('exportBtn');
const progressWrap = $('progressWrap');
const progressFill = $('progressFill');
const progressText = $('progressText');
const errorBox = $('errorBox');

const state = {
  file: null,
  objectUrl: null,
  duration: 0,
  trimIn: 0,
  trimOut: 0,
  volume: 1,
  playing: false,
  exporting: false,
  ffmpeg: null,
  ffmpegLoading: null,
  timelineDragMode: null,
};

const timeline = createTimeline({
  onSeek(time) {
    video.currentTime = time;
    updatePlayheadUI(time);
  },
  onTrimChange(trimIn, trimOut) {
    state.trimIn = trimIn;
    state.trimOut = trimOut;
    updateReadouts();

    // Show the exact frame being cut (during handle drag, or while paused)
    const mode = state.timelineDragMode;
    let previewTime = null;
    if (mode === 'in') previewTime = trimIn;
    else if (mode === 'out') previewTime = trimOut;
    else if (!state.playing) previewTime = trimIn;

    if (previewTime !== null) {
      video.currentTime = previewTime;
      updatePlayheadUI(previewTime);
    }
  },
  onDragStart(mode) {
    pauseVideo();
    state.timelineDragMode = mode === 'playhead' ? null : mode;
  },
  onDragEnd() {
    state.timelineDragMode = null;
  },
});

function formatBytes(bytes) {
  if (!bytes) return '—';
  const units = ['B', 'KB', 'MB', 'GB'];
  let i = 0;
  let size = bytes;
  while (size >= 1024 && i < units.length - 1) {
    size /= 1024;
    i++;
  }
  return `${size.toFixed(size >= 100 || i === 0 ? 0 : 1)} ${units[i]}`;
}

function setStatus(text, type = '') {
  statusPill.textContent = text;
  statusPill.className = 'pill' + (type ? ` ${type}` : '');
}

function showError(message) {
  errorBox.textContent = message;
  errorBox.classList.add('visible');
}

function clearError() {
  errorBox.textContent = '';
  errorBox.classList.remove('visible');
}

function setControlsEnabled(enabled) {
  [playBtn, seek, setInBtn, setOutBtn, volume, formatSelect].forEach((el) => {
    el.disabled = !enabled;
  });
  timeline.setEnabled(enabled);
  exportBtn.disabled = !enabled || state.exporting;
}

function updateReadouts() {
  const { trimIn, trimOut } = state;
  inLabel.textContent = formatTimecode(trimIn);
  outLabel.textContent = formatTimecode(trimOut);
  durLabel.textContent = formatTimecode(Math.max(0, trimOut - trimIn));
  metaDuration.textContent = formatTimecode(state.duration);
}

function updatePlayheadUI(current) {
  timeNow.textContent = formatTimecode(current);
  if (state.duration > 0) {
    seek.value = String(Math.round((current / state.duration) * 1000));
  }
  timeline.setPlayhead(current);
}

function setPlayIcon(playing) {
  playIcon.innerHTML = playing
    ? '<path d="M7 6h3.5v12H7zM13.5 6H17v12h-3.5z"/>'
    : '<path d="M8 6.5v11l9-5.5L8 6.5Z"/>';
}

let rafId = null;

function startRafLoop() {
  if (rafId) return;
  const loop = () => {
    rafId = null;
    if (!state.playing) return;
    const t = video.currentTime;
    updatePlayheadUI(t);
    if (t >= state.trimOut - 0.02) {
      pauseVideo();
      video.currentTime = state.trimOut;
      updatePlayheadUI(state.trimOut);
      return;
    }
    rafId = requestAnimationFrame(loop);
  };
  rafId = requestAnimationFrame(loop);
}

async function loadFile(file) {
  if (!file) return;
  clearError();

  if (!file.type.startsWith('video/') && !/\.(mp4|mov|webm|mkv|avi|m4v|ogv|ogg)$/i.test(file.name)) {
    showError('Por favor selecciona un archivo de video válido (MP4, WebM, MOV, etc.).');
    return;
  }

  pauseVideo();
  timeline.clear();

  if (state.objectUrl) URL.revokeObjectURL(state.objectUrl);
  state.file = file;
  state.objectUrl = URL.createObjectURL(file);

  projectName.textContent = file.name.replace(/\.[^.]+$/, '');
  projectName.title = file.name;
  metaSize.textContent = formatBytes(file.size);
  setStatus('Cargando video…', 'busy');

  const currentUrl = state.objectUrl;
  video.src = currentUrl;
  video.load();

  video.onloadedmetadata = async () => {
    if (state.objectUrl !== currentUrl) return;

    let dur = video.duration;
    if (!Number.isFinite(dur) || dur <= 0) {
      dur = await resolveStreamingDuration(video);
    }

    if (state.objectUrl !== currentUrl) return;

    if (!Number.isFinite(dur) || dur <= 0) {
      resetToEmpty('No se pudo leer la duración de este video. Intenta con MP4 o WebM.');
      return;
    }

    state.duration = dur;
    state.trimIn = 0;
    state.trimOut = dur;

    emptyState.style.display = 'none';
    video.currentTime = 0;
    timeTotal.textContent = formatTimecode(dur);
    updateReadouts();
    updatePlayheadUI(0);

    timeline.setMedia({ duration: dur, file, objectUrl: currentUrl });
    setControlsEnabled(true);
    setStatus('Listo');
  };

  video.onerror = () => {
    if (state.objectUrl !== currentUrl) return;
    resetToEmpty('Este formato de video no se puede reproducir en el navegador. Prueba con MP4 (H.264) o WebM.');
  };
}

function resetToEmpty(message) {
  state.file = null;
  state.duration = 0;
  state.trimIn = 0;
  state.trimOut = 0;
  video.removeAttribute('src');
  video.load();
  emptyState.style.display = '';
  projectName.textContent = 'Sin video cargado';
  metaDuration.textContent = '00:00.0';
  metaSize.textContent = '—';
  timeTotal.textContent = '00:00.0';
  timeline.clear();
  setControlsEnabled(false);
  updateReadouts();
  setStatus('Error al abrir', 'error');
  showError(message);
}

function resolveStreamingDuration(vid) {
  return new Promise((resolve) => {
    const cleanup = () => {
      vid.removeEventListener('durationchange', onDurationChange);
      vid.removeEventListener('timeupdate', onTimeUpdate);
      clearTimeout(timer);
    };
    const finish = (val) => {
      cleanup();
      vid.currentTime = 0;
      resolve(val);
    };
    const onDurationChange = () => {
      if (Number.isFinite(vid.duration) && vid.duration > 0) finish(vid.duration);
    };
    const onTimeUpdate = () => {
      if (Number.isFinite(vid.duration) && vid.duration > 0) finish(vid.duration);
    };
    const timer = setTimeout(() => finish(vid.duration), 4000);
    vid.addEventListener('durationchange', onDurationChange);
    vid.addEventListener('timeupdate', onTimeUpdate);
    vid.currentTime = 1e7;
  });
}

function pauseVideo() {
  video.pause();
  state.playing = false;
  setPlayIcon(false);
  if (rafId) {
    cancelAnimationFrame(rafId);
    rafId = null;
  }
}

async function togglePlay() {
  if (!state.file || state.exporting) return;
  clearError();

  if (state.playing) {
    pauseVideo();
    return;
  }

  if (video.currentTime >= state.trimOut - 0.05 || video.currentTime < state.trimIn) {
    video.currentTime = state.trimIn;
  }

  try {
    await video.play();
    state.playing = true;
    setPlayIcon(true);
    startRafLoop();
  } catch {
    showError('No se pudo iniciar la reproducción. Verifica que el navegador soporte este codec.');
  }
}

function seekToTime(t) {
  if (!state.duration) return;
  const clamped = Math.min(state.duration, Math.max(0, t));
  video.currentTime = clamped;
  updatePlayheadUI(clamped);
}

// File input + drag & drop
fileInput.addEventListener('change', (e) => {
  const file = e.target.files?.[0];
  if (file) loadFile(file);
  fileInput.value = '';
});

const dropTarget = $('stageDrop');
['dragenter', 'dragover'].forEach((evt) => {
  dropTarget.addEventListener(evt, (e) => {
    e.preventDefault();
    dropTarget.style.borderColor = 'var(--accent)';
  });
});
['dragleave', 'drop'].forEach((evt) => {
  dropTarget.addEventListener(evt, (e) => {
    e.preventDefault();
    dropTarget.style.borderColor = '';
  });
});
dropTarget.addEventListener('drop', (e) => {
  const file = e.dataTransfer?.files?.[0];
  if (file) loadFile(file);
});

// Playback controls
playBtn.addEventListener('click', togglePlay);
video.addEventListener('click', togglePlay);

video.addEventListener('timeupdate', () => {
  if (!state.playing) updatePlayheadUI(video.currentTime);
});

video.addEventListener('seeked', () => {
  if (!state.playing) updatePlayheadUI(video.currentTime);
});

video.addEventListener('ended', () => {
  pauseVideo();
  if (video.currentTime >= state.trimOut - 0.05) {
    seekToTime(state.trimIn);
  }
});

seek.addEventListener('input', () => {
  if (!state.duration) return;
  seekToTime((Number(seek.value) / 1000) * state.duration);
});

// Mark in/out buttons
setInBtn.addEventListener('click', () => {
  const nextIn = Math.min(Math.max(0, video.currentTime), state.trimOut - 0.2);
  state.trimIn = Math.max(0, nextIn);
  timeline.setTrim(state.trimIn, state.trimOut);
  updateReadouts();
  seekToTime(state.trimIn);
});

setOutBtn.addEventListener('click', () => {
  const nextOut = Math.min(state.duration, Math.max(video.currentTime, state.trimIn + 0.2));
  state.trimOut = nextOut;
  timeline.setTrim(state.trimIn, state.trimOut);
  updateReadouts();
  seekToTime(state.trimOut);
});

volume.addEventListener('input', () => {
  state.volume = Number(volume.value) / 100;
  video.volume = Math.min(1, state.volume);
  video.muted = state.volume === 0;
  volumeLabel.textContent = `${volume.value}%`;
});

// Keyboard shortcuts
window.addEventListener('keydown', (e) => {
  if (!state.file || state.exporting) return;
  const tag = document.activeElement?.tagName;
  if (tag === 'INPUT' || tag === 'SELECT' || tag === 'TEXTAREA') return;

  if (e.code === 'Space') {
    e.preventDefault();
    togglePlay();
  } else if (e.key === 'i' || e.key === 'I') {
    e.preventDefault();
    setInBtn.click();
  } else if (e.key === 'o' || e.key === 'O') {
    e.preventDefault();
    setOutBtn.click();
  } else if (e.key === 'ArrowLeft') {
    if (document.activeElement?.classList.contains('handle')) return;
    e.preventDefault();
    seekToTime(video.currentTime - 0.5);
  } else if (e.key === 'ArrowRight') {
    if (document.activeElement?.classList.contains('handle')) return;
    e.preventDefault();
    seekToTime(video.currentTime + 0.5);
  }
});

// FFmpeg lazy loader (served locally from ./vendor so no external CDN is needed)
const recentLogs = [];

async function getFFmpeg() {
  if (state.ffmpeg?.loaded) return state.ffmpeg;
  if (state.ffmpegLoading) return state.ffmpegLoading;

  state.ffmpegLoading = (async () => {
    const ffmpeg = new FFmpeg();
    ffmpeg.on('progress', ({ progress }) => {
      if (!state.exporting) return;
      const pct = Math.max(0, Math.min(100, Math.round(progress * 100)));
      progressFill.style.width = `${Math.max(8, pct)}%`;
      progressText.textContent = `Exportando video… ${pct}%`;
    });
    ffmpeg.on('log', ({ message }) => {
      recentLogs.push(message);
      if (recentLogs.length > 25) recentLogs.shift();
    });

    progressWrap.classList.add('visible');
    progressFill.style.width = '5%';
    progressText.textContent = 'Iniciando motor de exportación…';
    setStatus('Cargando FFmpeg…', 'busy');

    const controller = new AbortController();
    const timeout = setTimeout(() => controller.abort(), 45000);

    try {
      await ffmpeg.load({
        coreURL: `${window.location.origin}/vendor/core/ffmpeg-core.js`,
        wasmURL: `${window.location.origin}/vendor/core/ffmpeg-core.wasm`,
      }, { signal: controller.signal });
    } finally {
      clearTimeout(timeout);
    }

    state.ffmpeg = ffmpeg;
    setStatus('Listo');
    return ffmpeg;
  })();

  try {
    return await state.ffmpegLoading;
  } catch (err) {
    if (err?.name === 'AbortError') {
      throw new Error('El motor de exportación tardó demasiado en iniciar. Vuelve a intentarlo.');
    }
    throw err;
  } finally {
    state.ffmpegLoading = null;
  }
}

function triggerDownload(blob, filename) {
  const url = URL.createObjectURL(blob);
  const a = document.createElement('a');
  a.href = url;
  a.download = filename;
  document.body.appendChild(a);
  a.click();
  a.remove();
  setTimeout(() => URL.revokeObjectURL(url), 10000);
}

exportBtn.addEventListener('click', async () => {
  if (!state.file || state.exporting) return;
  clearError();

  const durationCut = state.trimOut - state.trimIn;
  if (durationCut < 0.2) {
    showError('El fragmento seleccionado es demasiado corto (mínimo 0.2 s).');
    return;
  }

  state.exporting = true;
  pauseVideo();
  setControlsEnabled(false);
  exportBtn.disabled = true;
  progressWrap.classList.add('visible');
  progressFill.style.width = '0%';
  progressText.textContent = 'Preparando exportación…';

  let inputName = '';
  let outputName = '';
  let mounted = false;

  try {
    const ffmpeg = await getFFmpeg();

    setStatus('Exportando…', 'busy');
    const originalExt = (state.file.name.match(/\.([^.]+)$/)?.[1] || 'mp4').toLowerCase();
    const safeExt = originalExt.replace(/[^a-z0-9]/g, '') || 'mp4';
    inputName = `input.${safeExt}`;
    const fmt = formatSelect.value;
    outputName = `output.${fmt}`;
    const outExt = fmt === 'mp4' ? 'mp4' : 'webm';

    await ffmpeg.writeFile(inputName, await fetchFile(state.file));
    mounted = true;

    progressFill.style.width = '8%';
    progressText.textContent = 'Cortando y codificando video…';

    const start = state.trimIn.toFixed(3);
    const dur = durationCut.toFixed(3);

    const args = ['-ss', start, '-i', inputName, '-t', dur];

    if (fmt === 'mp4') {
      args.push(
        '-c:v', 'libx264',
        '-preset', 'veryfast',
        '-crf', '23',
        '-pix_fmt', 'yuv420p',
      );
      args.push('-af', `volume=${state.volume}`, '-c:a', 'aac', '-b:a', '128k');
      args.push('-movflags', '+faststart');
    } else {
      args.push(
        '-c:v', 'libvpx',
        '-b:v', '1M',
        '-crf', '30',
        '-threads', '1',
      );
      args.push('-af', `volume=${state.volume}`, '-c:a', 'libopus');
    }

    args.push(outputName);

    recentLogs.length = 0;
    const exitCode = await ffmpeg.exec(args);
    if (exitCode !== 0) {
      const tail = recentLogs
        .filter((l) => !l.startsWith('frame='))
        .slice(-4)
        .join(' ');
      throw new Error(`El codificador terminó con error (código ${exitCode}). ${tail}`.trim());
    }

    const data = await ffmpeg.readFile(outputName);
    const mimeType = fmt === 'mp4' ? 'video/mp4' : 'video/webm';
    const blob = new Blob([data.buffer], { type: mimeType });

    const baseName = (state.file.name.replace(/\.[^.]+$/, '') || 'video').replace(/[^\w\-]+/g, '_');
    const downloadName = `${baseName}_recorte.${outExt}`;

    progressFill.style.width = '100%';
    progressText.textContent = `Listo: ${downloadName} (${formatBytes(blob.size)})`;
    setStatus('Exportado');
    triggerDownload(blob, downloadName);
  } catch (err) {
    console.error(err);
    if (state.ffmpeg && mounted) {
      try { state.ffmpeg.terminate(); } catch {}
      state.ffmpeg = null;
    }
    const detail = String(err?.message || err).replace(/^Error:\s*/i, '');
    showError('No se pudo exportar el video. Detalle: ' + detail);
    setStatus('Error al exportar', 'error');
  } finally {
    if (mounted && state.ffmpeg) {
      try { await state.ffmpeg.deleteFile(inputName); } catch {}
      try { await state.ffmpeg.deleteFile(outputName); } catch {}
    }
    state.exporting = false;
    setControlsEnabled(true);
  }
});

// Initial disabled state
timeline.setEnabled(false);
