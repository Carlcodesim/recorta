# Recorta — editor de video minimalista para Windows

Editor de video minimalista, rápido y **100% local**: tus videos nunca se suben a ningún servidor.

La aplicación principal es **nativa para Windows** (C#, WPF y .NET 10), con reproducción nativa mediante **LibVLC** y exportación con **FFmpeg nativo**. También se incluye en la raíz del repositorio la versión web original, que funciona íntegramente en el navegador con `ffmpeg.wasm`.

## Descargar (la forma más fácil, sin configurar nada)

👉 **[Descargar Recorta para Windows (ZIP)](https://github.com/Carlcodesim/recorta/releases/latest/download/Recorta-win-x64.zip)**

1. Descarga el ZIP.
2. Extrae **toda** la carpeta (por ejemplo en `C:\Recorta` o en el Escritorio).
3. Abre **`Recorta.exe`**.

**Requisitos:** Windows 10 u 11 de 64 bits (x64). No necesitas instalar .NET, FFmpeg ni nada más: ya viene todo incluido.

> Si Windows SmartScreen muestra un aviso (la app no tiene firma digital), pulsa **Más información → Ejecutar de todas formas**.
>
> Importante: no muevas `Recorta.exe` fuera de la carpeta extraída; necesita las carpetas `ffmpeg/` y `libvlc/` que vienen junto a él.

## Funciones

- **Línea de tiempo completa**:
  - Pista **V1** con miniaturas de fotogramas distribuidas a lo largo del clip.
  - Pista **A1** con la onda de audio real, resaltada dentro del tramo seleccionado.
  - Regla de tiempos adaptativa (segundos / minutos).
  - **Asas arrastrables** de entrada y salida directamente sobre la pista, con vista previa del fotograma en vivo.
  - **Cabezal arrastrable** y clic en cualquier punto de la pista para saltar a ese instante.
  - Zonas fuera del recorte atenuadas y botón **Restablecer recorte**.
- **Vista previa limitada al recorte**: al reproducir desde antes de la entrada o pasar la salida, salta automáticamente al punto de entrada.
- **Ajuste de volumen** (0–150 %) con preescucha en tiempo real durante la reproducción.
- **Tres formatos de exportación** (MP4 preciso, MP4 rápido sin recodificar y WebM).
- **Abrir archivos** con el botón *Abrir video*, con **arrastrar y soltar** sobre la ventana, con `Ctrl+O` o pasando la ruta del video como argumento a `Recorta.exe`.
- Estética minimalista en tonos piedra cálidos con acento coral, interfaz en español y compatibilidad con escalado DPI por monitor (125 %, 150 %, etc.).

## App nativa de Windows (recomendada)

### Para usarla (sin instalar nada más)

Requisito: **Windows 10 u 11 de 64 bits (x64)**. No hace falta tener instalado .NET, Visual Studio ni FFmpeg.

1. Descarga o genera el paquete `Recorta-win-x64.zip` (ver más abajo cómo compilarlo).
2. Extrae **todo el contenido** del ZIP en una carpeta (por ejemplo `C:\Recorta`). No copies `Recorta.exe` suelto a otro sitio: necesita las carpetas `ffmpeg/` y `libvlc/` que están junto a él.
3. Ejecuta **`Recorta.exe`**.

> Si Windows SmartScreen muestra un aviso por ser una aplicación sin firma digital, pulsa **Más información → Ejecutar de todas formas**.

### Compilar y ejecutar con un doble clic

Requisito para compilar: **[.NET 10 SDK](https://dotnet.microsoft.com/download)** (x64).

Haz doble clic en **`Recorta-Nativo.bat`**. La primera vez:

1. Descarga FFmpeg 9.1 nativo (`ffmpeg.exe` y `ffprobe.exe`) en `tools/ffmpeg/` si aún no está.
2. Publica la aplicación autocontenida (*self-contained*, `win-x64`) en `dist/Recorta/`, incluyendo FFmpeg y LibVLC junto al ejecutable.
3. Abre `Recorta.exe`.

Las siguientes veces abre directamente la versión ya compilada.

### Generar el ZIP portable

Desde PowerShell, en la raíz del repositorio:

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File scripts\build-native.ps1 -Zip
```

Genera:

- `dist/Recorta/Recorta.exe` — carpeta lista para ejecutar directamente.
- `dist/Recorta-win-x64.zip` — paquete portable completo para copiar a cualquier PC con Windows 10/11 x64.

Si solo quieres la carpeta `dist/Recorta` sin crear el ZIP, omite `-Zip`.

### Formatos de exportación

| Opción | Códecs | Cuándo usarla |
| --- | --- | --- |
| **MP4 · Preciso (H.264 + AAC)** | `libx264` + `aac` | Recorte exacto al milisegundo y aplica el volumen elegido. Es la opción universal. |
| **MP4 · Rápido (sin recodificar)** | copia directa (`-c copy`) | Casi instantáneo y sin pérdida de calidad. Corta en el fotograma clave más cercano y conserva el volumen original. |
| **WebM · VP8 + Opus** | `libvpx` + `libopus` | Formato abierto ideal para web; recodifica vídeo y audio. |

Para entrada, LibVLC y FFmpeg aceptan la mayoría de formatos habituales (MP4, WebM, MKV, MOV, AVI, etc.). Si el video no tiene pista de audio, la exportación omite automáticamente el filtro de volumen y el códec de audio.

### Atajos de teclado

| Tecla | Acción |
| --- | --- |
| `Espacio` | Reproducir / pausar |
| `I` | Marcar punto de entrada en el cabezal |
| `O` | Marcar punto de salida en el cabezal |
| `←` / `→` | Retroceder / avanzar 0,5 s |
| `Ctrl+O` | Abrir video |
| `Esc` | Cancelar la exportación en curso (borra el archivo parcial) |

También puedes abrir un video directamente desde terminal:

```powershell
& ".\dist\Recorta\Recorta.exe" "C:\Videos\mi clip.mp4"
```

### Arquitectura de la app nativa

- **`src/Recorta/`** — proyecto WPF (`net10.0-windows`, `win-x64`).
  - `Controls/TimelineControl.cs` — línea de tiempo dibujada vectorialmente con `OnRender` (regla, fotogramas, onda, asas, cabezal), gestión de arrastre con captura de ratón, eventos de previsualización limitados en frecuencia y soporte de UI Automation (`ItemStatus`).
  - `Services/PlayerService.cs` — vista previa nativa con **LibVLCSharp.WPF** y **VideoLAN.LibVLC.Windows** (`libvlc/win-x64`).
  - `Services/FFmpegService.cs` — localización / descarga de FFmpeg, análisis con `ffprobe`, generación de miniaturas y onda PCM, y exportación con `ffmpeg.exe`. Busca FFmpeg en este orden:
    1. Carpeta `ffmpeg/` junto a `Recorta.exe`.
    2. `%LOCALAPPDATA%\Recorta\ffmpeg` (donde se guarda si la app lo descarga automáticamente).
    3. `tools/ffmpeg/` subiendo directorios (cómodo al depurar desde Visual Studio).
    4. Carpetas incluidas en la variable de entorno `PATH`.
  - `Services/ProcessRunner.cs` — ejecución de procesos externos sin `cmd.exe` (`ProcessStartInfo.ArgumentList`), con codificación UTF-8, lectura de `-progress pipe:1`, cancelación mediante cierre del árbol de procesos y borrado del archivo incompleto.
  - `Models/` — estado del recorte (`TrimState`, separación mínima de 0,2 s), metadatos del medio y presets de exportación.
- **`scripts/setup-native.ps1`** — descarga FFmpeg 9.1 (build essentials de `GyanD/codexffmpeg`) en `tools/ffmpeg/` usando `curl.exe`. Es idempotente.
- **`scripts/build-native.ps1`** — ejecuta `setup-native.ps1`, publica self-contained con `dotnet publish` y verifica que `Recorta.exe`, `ffmpeg/ffmpeg.exe` y `libvlc/win-x64/libvlc.dll` estén presentes.

## Pruebas

### 1. Pruebas de integración (modelos + FFmpeg real)

Generan clips de prueba con FFmpeg y verifican recorte, miniaturas, onda, formatos y cancelación:

```powershell
dotnet run --project tests/Recorta.Tests/Recorta.Tests.csproj -c Release
```

Cubre 12 casos: límites de `TrimState`, formato de tiempos, lectura con `ffprobe`, miniaturas 192×108 congeladas para cruzar hilos, onda de audio real, MP4 preciso con recorte exacto, MP4 rápido sin recodificar, WebM VP8/Opus, MP4 sin pista de audio, entrada WebM y cancelación a mitad de exportación (sin archivo parcial ni procesos `ffmpeg` huérfanos). Devuelve código de salida `0` si todo pasa.

### 2. Prueba E2E de interfaz nativa

`scripts/test-native-ui.ps1` abre la app real ya publicada, carga un clip de 12 s (lo genera solo si no pasas `-InputMp4`), comprueba la reproducción/pausa con LibVLC, arrastra las asas con el ratón, usa atajos de teclado, abre el diálogo nativo de Guardar, exporta un MP4 y verifica su duración real con `ffprobe`.

> **Aviso**: la prueba mueve el cursor y cambia la ventana activa de tu escritorio. **No toques el ratón ni el teclado mientras se ejecuta.**

```powershell
# 1) Compilar la app publicada (una vez)
powershell -NoProfile -ExecutionPolicy Bypass -File scripts\build-native.ps1

# 2) Ejecutar la prueba E2E (Windows PowerShell en modo STA)
powershell -NoProfile -Sta -ExecutionPolicy Bypass -File scripts\test-native-ui.ps1
```

Para probar el ejecutable extraído de un ZIP en otra carpeta, pásale `-ExePath "C:\ruta\a\Recorta.exe"`.

## Versión web (alternativa, en el navegador)

Si prefieres usarla sin compilar nada de .NET, en la raíz del repositorio está la versión original en HTML, CSS y JavaScript puros, que procesa todo localmente con **FFmpeg compilado a WebAssembly** (`@ffmpeg/ffmpeg` + `@ffmpeg/core`).

Requisito: **Node.js 18 o superior**.

- **Doble clic en `iniciar.bat`**: instala dependencias la primera vez, inicia el servidor local y abre `http://localhost:5173`.
- O desde terminal:

```powershell
npm install   # descarga @ffmpeg/* y copia el core WASM a vendor/ para uso offline
npm start     # sirve en http://localhost:5173
```

La versión web incluye la misma línea de tiempo con miniaturas, onda de audio, regla adaptativa y asas arrastrables, recorte limitado en la vista previa, ajuste de volumen y exportación local a MP4 preciso, MP4 rápido o WebM. No sube ningún archivo a internet.

## Estructura del repositorio

```
Recorta-Nativo.bat        Compila (si hace falta) y abre la app nativa de Windows
Recorta.slnx              Solución .NET 10 (app WPF + pruebas de integración)
src/Recorta/              Código de la aplicación nativa WPF (.NET 10)
tests/Recorta.Tests/      Pruebas de integración con FFmpeg real
scripts/                  Scripts de build, descarga de FFmpeg y prueba UI E2E
iniciar.bat, server.mjs   Lanzador y servidor local de la versión web
index.html, app.js,       Código de la versión web (navegador + ffmpeg.wasm)
styles.css, timeline.js
```

## Privacidad y terceros

Todo el procesamiento ocurre en tu equipo. La única conexión de red que puede hacer la app nativa es descargar FFmpeg la primera vez **si** no lo encuentra ya junto al ejecutable o en las carpetas de desarrollo.

Componentes de terceros incluidos en el paquete nativo:

- **FFmpeg** (binarios de `GyanD/codexffmpeg`), bajo sus respectivas licencias LGPL/GPL según configuración de compilación.
- **VLC / LibVLC** (`VideoLAN.LibVLC.Windows`, LibVLCSharp), bajo licencia LGPL-2.1+.
