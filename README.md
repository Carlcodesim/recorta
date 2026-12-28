# Recorta — editor de video minimalista

Editor de video minimalista que funciona **100% en tu navegador**. Los archivos nunca se suben a internet: la vista previa usa la API nativa de `<video>` y la exportación se procesa localmente con FFmpeg compilado a WebAssembly (`ffmpeg.wasm`).

## Características

- **Línea de tiempo a ancho completo** con:
  - **Miniaturas de fotogramas** distribuidas a lo largo del clip (pista `V1`).
  - **Onda de audio** calculada en el navegador (pista `A1`), resaltada dentro de la selección.
  - **Regla de tiempos** adaptativa (segundos / minutos).
  - **Asas arrastrables** de entrada y salida directamente sobre la pista, con vista previa instantánea del fotograma exacto.
  - **Cabezal arrastrable** y clic en cualquier parte de la pista para saltar.
  - Atenuación visual de las zonas fuera del recorte y botón **Restablecer recorte**.
  - Teclado sobre las asas (`←` / `→` ajusta 0.1 s, con `Shift` ajusta 1 s).
- **Vista previa limitada al tramo seleccionado**, con cabezal fluido durante la reproducción.
- **Recorte exacto al milisegundo** (re-codificación con FFmpeg).
- **Ajuste de volumen** (0% a 150%) y silencio.
- **Exportación a MP4 (H.264 + AAC)** o **WebM (VP8 + Opus)**.
- **Arrastrar y soltar** archivos en la vista previa.
- Compatible con archivos **WebM grabados en el navegador** (duración `Infinity` resuelta automáticamente).
- **Funciona sin conexión** después de instalar dependencias: el motor de FFmpeg se sirve desde el propio servidor local (`./vendor`), sin CDNs externos.

## Requisitos

- [Node.js](https://nodejs.org/) 18 o superior (probado en Node 26). Solo se usa para servir archivos estáticos y copiar el motor WASM.

## Cómo empezar

```bash
# 1. Clonar el repositorio
git clone https://github.com/Carlcodesim/recorta.git
cd recorta

# 2. Instalar dependencias (además copia el motor de FFmpeg a ./vendor automáticamente)
npm install

# 3. Iniciar el servidor
npm start
```

Abre **http://localhost:5173** en tu navegador (Chrome, Edge o Firefox de escritorio recomendados).

### En Windows (acceso directo)

También puedes hacer doble clic en **`iniciar.bat`**: instala las dependencias si es la primera vez, inicia el servidor y abre el editor en tu navegador automáticamente.

### Cambiar el puerto

Por defecto usa el puerto `5173`. Puedes cambiarlo con la variable de entorno `PORT`:

```bash
PORT=8080 npm start
```

## Uso

1. Haz clic en **Abrir video** o arrastra un archivo a la vista previa (MP4, WebM, etc. — los formatos que tu navegador reproduzca).
2. Ajusta el fragmento arrastrando las **asas coral** en la línea de tiempo, haciendo clic en la pista y pulsando `I` / `O`, o usando los botones **Marcar entrada** y **Marcar salida**.
3. Opcional: ajusta el **volumen** y elige **formato** (`MP4` o `WebM`).
4. Pulsa **Exportar recorte**. Cuando termine, el archivo se descargará automáticamente.

## Atajos de teclado

| Tecla | Acción |
|---|---|
| `Espacio` | Reproducir / Pausar |
| `I` | Marcar punto de entrada en el tiempo actual |
| `O` | Marcar punto de salida en el tiempo actual |
| `←` / `→` | Retroceder / Avanzar 0.5 segundos |
| `←` / `→` (sobre un asa) | Ajustar la entrada/salida 0.1 s (1 s con `Shift`) |

## Estructura del proyecto

```
.
├── index.html               # Interfaz principal
├── styles.css               # Estilos minimalistas (sin frameworks CSS)
├── app.js                   # Lógica de reproducción, recorte y exportación
├── timeline.js              # Línea de tiempo: miniaturas, onda de audio, regla y asas
├── server.mjs               # Servidor estático local sin dependencias (Node http)
├── scripts/
│   └── setup-vendor.mjs     # Copia los archivos WASM de node_modules a vendor/
├── iniciar.bat              # Lanzador para Windows
└── package.json
```

Tras `npm install`, se crean dos carpetas que están en `.gitignore`:

- `node_modules/` — paquetes npm (`@ffmpeg/ffmpeg`, `@ffmpeg/core`, `@ffmpeg/util`).
- `vendor/` — copia local del worker y del core `.wasm` para servirlos desde el mismo origen sin problemas de CORS ni CDNs.

## Notas técnicas

- Sin frameworks, sin bundlers y sin paso de compilación: ES Modules nativos en el navegador.
- Se evita `@ffmpeg/core-mt` (multihilo) a propósito para no requerir cabeceras `Cross-Origin-Opener-Policy` / `Cross-Origin-Embedder-Policy` (que suelen romper recursos externos y fuentes).
- Para WebM se usa VP8 (`libvpx`) + Opus (`libopus`), que resulta estable en la compilación single-thread de `@ffmpeg/core`.

