import fs from 'node:fs';
import path from 'node:path';
import { fileURLToPath } from 'node:url';

const __dirname = path.dirname(fileURLToPath(import.meta.url));
const root = path.resolve(__dirname, '..');

const targets = [
  {
    from: path.join(root, 'node_modules', '@ffmpeg', 'ffmpeg', 'dist', 'esm'),
    to: path.join(root, 'vendor', 'ffmpeg'),
    filter: (name) => name.endsWith('.js') || name.endsWith('.mjs'),
  },
  {
    from: path.join(root, 'node_modules', '@ffmpeg', 'core', 'dist', 'esm'),
    to: path.join(root, 'vendor', 'core'),
    filter: (name) => name === 'ffmpeg-core.js' || name === 'ffmpeg-core.wasm',
  },
  {
    from: path.join(root, 'node_modules', '@ffmpeg', 'util', 'dist', 'esm'),
    to: path.join(root, 'vendor', 'util'),
    filter: (name) => name.endsWith('.js'),
  },
];

function copyMatching(fromDir, toDir, filter) {
  if (!fs.existsSync(fromDir)) {
    console.warn(`[setup-vendor] No encontrado: ${fromDir}`);
    return false;
  }
  fs.mkdirSync(toDir, { recursive: true });
  for (const entry of fs.readdirSync(fromDir, { withFileTypes: true })) {
    if (!entry.isFile() || !filter(entry.name)) continue;
    const src = path.join(fromDir, entry.name);
    const dst = path.join(toDir, entry.name);
    const srcSize = fs.statSync(src).size;
    if (fs.existsSync(dst) && fs.statSync(dst).size === srcSize) continue;
    fs.copyFileSync(src, dst);
  }
  return true;
}

let ok = true;
for (const t of targets) {
  ok = copyMatching(t.from, t.to, t.filter) && ok;
}

if (!ok) {
  console.warn('[setup-vendor] Ejecuta "npm install" primero para descargar @ffmpeg/core, @ffmpeg/ffmpeg y @ffmpeg/util.');
  process.exitCode = 1;
} else {
  console.log('[setup-vendor] Motor de FFmpeg listo en ./vendor (sin CDN externo).');
}
