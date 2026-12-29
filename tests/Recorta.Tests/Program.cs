using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Windows.Media.Imaging;
using Recorta.Models;
using Recorta.Services;

namespace Recorta.Tests;

public static class Program
{
    private static int _passed;
    private static int _failed;

    public static async Task<int> Main(string[] args)
    {
        string workDir = args.Length > 0
            ? args[0]
            : Path.Combine(Path.GetTempPath(), "recorta-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(workDir);

        // Aislar la caché de disco de la caché real del usuario durante toda la suite.
        MediaCacheService.RootDirectoryOverride = Path.Combine(workDir, "cache_raiz");
        MediaCacheService.ResetHitCounts();
        GpuEncoderService.ClearFailingMarks();

        Console.WriteLine($"Directorio de pruebas: {workDir}");

        await RunTest("TrimState respeta límites y hueco mínimo", TestTrimState);
        await RunTest("TimeFormatter formatea tiempos y reglas", TestTimeFormatter);

        string ffmpeg = FFmpegService.FfmpegPath;
        Console.WriteLine($"FFmpeg: {ffmpeg}");

        // Precalentar la detección GPU compartida antes de las pruebas de cancelación,
        // para que los mini-encodes de sondeo no coincidan con las comprobaciones de huérfanos.
        _ = await GpuEncoderService.GetAvailableAsync();

        // Generar clips de prueba
        string mp4Path = Path.Combine(workDir, "clip prueba 12s.mp4"); // con espacio para probar rutas
        string webmPath = Path.Combine(workDir, "clip_prueba.webm");
        string noAudioPath = Path.Combine(workDir, "sin_audio.mp4");

        await RunTest("Generar clip MP4 de prueba (12s con audio)", async () =>
        {
            await CreateClip(ffmpeg, mp4Path, "12", withAudio: true, format: "mp4");
        });

        await RunTest("ProbeAsync lee duración, resolución y audio del MP4", async () =>
        {
            var info = await FFmpegService.ProbeAsync(mp4Path);
            Assert(Math.Abs(info.DurationSeconds - 12) < 0.3, $"Duración esperada ~12s, obtenida {info.DurationSeconds}");
            Assert(info.HasAudio, "Se esperaba pista de audio");
            Assert(info.Width == 640 && info.Height == 360, $"Resolución esperada 640x360, obtenida {info.Width}x{info.Height}");
        });

        await RunTest("GenerateThumbnailsAsync genera miniaturas válidas y ordenadas", async () =>
        {
            var thumbs = await FFmpegService.GenerateThumbnailsAsync(mp4Path, 12, 10);
            Assert(thumbs.Count == 10, $"Se esperaban 10 miniaturas, obtenidas {thumbs.Count}");
            foreach (var t in thumbs)
            {
                Assert(t.PixelWidth == 192 && t.PixelHeight == 108, $"Miniatura debe ser 192x108, es {t.PixelWidth}x{t.PixelHeight}");
                Assert(t.IsFrozen, "Las miniaturas deben estar congeladas para cruzar hilos");
            }
        });

        await RunTest("ComputeWaveformAsync detecta onda de audio real", async () =>
        {
            var peaks = await FFmpegService.ComputeWaveformAsync(mp4Path, 12, 480);
            Assert(peaks is not null && peaks.Length == 480, "Waveform nulo o longitud incorrecta");
            float max = peaks!.Max();
            Assert(max > 0.95f && max <= 1.001f, $"Pico máximo esperado ~1.0, obtenido {max}");
            int nonZero = peaks!.Count(p => p > 0.1f);
            Assert(nonZero > 300, $"Onda debería tener actividad en la mayoría de buckets, activos {nonZero}");
        });

        string preciseOut = Path.Combine(workDir, "salida_precisa.mp4");
        await RunTest("ExportAsync MP4 preciso corta con precisión exacta (2.5s a 8.25s = 5.75s)", async () =>
        {
            var req = new ExportRequest(mp4Path, preciseOut, 2.5, 5.75, ExportFormatKind.Mp4Precise, 50, true);
            double lastProgress = 0;
            var prog = new Progress<double>(p => lastProgress = p);
            await FFmpegService.ExportAsync(req, prog, CancellationToken.None);

            Assert(File.Exists(preciseOut) && new FileInfo(preciseOut).Length > 10000, "Archivo de salida inválido");
            var outInfo = await FFmpegService.ProbeAsync(preciseOut);
            Assert(Math.Abs(outInfo.DurationSeconds - 5.75) < 0.2, $"Duración esperada ~5.75s, obtenida {outInfo.DurationSeconds}");
            Assert(outInfo.HasAudio, "Salida debe conservar audio");
        });

        await RunTest("ExportAsync MP4 rápido (copy) genera MP4 válido muy rápido", async () =>
        {
            string fastOut = Path.Combine(workDir, "salida_rapida.mp4");
            var sw = Stopwatch.StartNew();
            var req = new ExportRequest(mp4Path, fastOut, 2.0, 4.0, ExportFormatKind.Mp4FastCopy, 100, true);
            await FFmpegService.ExportAsync(req, null, CancellationToken.None);
            sw.Stop();
            var outInfo = await FFmpegService.ProbeAsync(fastOut);
            Assert(outInfo.DurationSeconds >= 3.5 && outInfo.DurationSeconds <= 6.0, $"Duración copy fuera de rango: {outInfo.DurationSeconds}");
            Console.WriteLine($"   [info] Corte rápido completado en {sw.ElapsedMilliseconds} ms");
        });

        await RunTest("ExportAsync WebM genera contenedor WebM válido con VP8", async () =>
        {
            string webmOut = Path.Combine(workDir, "salida.webm");
            var req = new ExportRequest(mp4Path, webmOut, 1.0, 3.0, ExportFormatKind.Webm, 100, true);
            await FFmpegService.ExportAsync(req, null, CancellationToken.None);

            byte[] header = new byte[4];
            using (var fs = File.OpenRead(webmOut)) _ = fs.Read(header, 0, 4);
            Assert(header[0] == 0x1A && header[1] == 0x45 && header[2] == 0xDF && header[3] == 0xA3, "Cabecera EBML de WebM inválida");
            var outInfo = await FFmpegService.ProbeAsync(webmOut);
            Assert(outInfo.VideoCodec == "vp8", $"Codec esperado vp8, obtenido {outInfo.VideoCodec}");
            Assert(Math.Abs(outInfo.DurationSeconds - 3.0) < 0.35, $"Duración WebM esperada ~3.0s, obtenida {outInfo.DurationSeconds}");
        });

        await RunTest("ExportAsync en video sin pista de audio (no falla con filtro de volumen)", async () =>
        {
            await CreateClip(ffmpeg, noAudioPath, "5", withAudio: false, format: "mp4");
            var info = await FFmpegService.ProbeAsync(noAudioPath);
            Assert(!info.HasAudio, "El clip de prueba no debería tener audio");

            string noAudioOut = Path.Combine(workDir, "sin_audio_recorte.mp4");
            var req = new ExportRequest(noAudioPath, noAudioOut, 1.0, 2.5, ExportFormatKind.Mp4Precise, 80, info.HasAudio);
            await FFmpegService.ExportAsync(req, null, CancellationToken.None);
            var outInfo = await FFmpegService.ProbeAsync(noAudioOut);
            Assert(Math.Abs(outInfo.DurationSeconds - 2.5) < 0.2, $"Duración esperada ~2.5s, obtenida {outInfo.DurationSeconds}");
            Assert(!outInfo.HasAudio, "La salida no debería tener audio");
        });

        await RunTest("ExportAsync acepta entrada WebM", async () =>
        {
            await CreateClip(ffmpeg, webmPath, "6", withAudio: true, format: "webm");
            var info = await FFmpegService.ProbeAsync(webmPath);
            Assert(Math.Abs(info.DurationSeconds - 6) < 0.5, $"Duración WebM entrada inesperada: {info.DurationSeconds}");
            string webmCutOut = Path.Combine(workDir, "desde_webm.mp4");
            var req = new ExportRequest(webmPath, webmCutOut, 1.0, 2.0, ExportFormatKind.Mp4Precise, 100, info.HasAudio);
            await FFmpegService.ExportAsync(req, null, CancellationToken.None);
            var outInfo = await FFmpegService.ProbeAsync(webmCutOut);
            Assert(Math.Abs(outInfo.DurationSeconds - 2.0) < 0.2, $"Duración esperada ~2.0s, obtenida {outInfo.DurationSeconds}");
        });

        await RunTest("ExportAsync cancelación detiene FFmpeg y limpia archivo parcial", async () =>
        {
            string cancelOut = Path.Combine(workDir, "cancelado.mp4");
            using var cts = new CancellationTokenSource();
            cts.CancelAfter(TimeSpan.FromMilliseconds(350));

            var req = new ExportRequest(mp4Path, cancelOut, 0, 12, ExportFormatKind.Mp4Precise, 100, true);
            bool canceled = false;
            try
            {
                await FFmpegService.ExportAsync(req, null, cts.Token);
            }
            catch (OperationCanceledException)
            {
                canceled = true;
            }

            Assert(canceled, "Se esperaba OperationCanceledException");
            Assert(!File.Exists(cancelOut), "El archivo parcial debió eliminarse al cancelar");

            // Verificar que no quedan procesos ffmpeg huérfanos corriendo de esta prueba
            await Task.Delay(500);
            var orphans = Process.GetProcessesByName("ffmpeg");
            Assert(orphans.Length == 0, $"Quedan {orphans.Length} procesos ffmpeg abiertos tras cancelar");
        });

        // ==================== CACHÉ LOCAL ====================

        await RunTest("Caché guarda y reutiliza metadatos, miniaturas y onda (2ª carga sin recalcular)", async () =>
        {
            string src = Path.Combine(workDir, "cache_hit.mp4");
            File.Copy(mp4Path, src, overwrite: true);

            MediaCacheService.ResetHitCounts();

            // 1ª pasada: debe consultar ffprobe/ffmpeg y escribir en disco
            var info1 = await FFmpegService.ProbeAsync(src);
            var thumbs1 = await FFmpegService.GenerateThumbnailsAsync(src, info1.DurationSeconds, 10);
            var wave1 = await FFmpegService.ComputeWaveformAsync(src, info1.DurationSeconds, 480);
            Assert(MediaCacheService.GetHitCounts() == (0, 0, 0), "La 1ª pasada no debería acertar en caché");

            string entryDir = MediaCacheService.GetEntryDirectory(src);
            Assert(File.Exists(Path.Combine(entryDir, "info.json")), "No se escribió info.json");
            Assert(File.Exists(Path.Combine(entryDir, "thumbs_10.json")), "No se escribió el manifiesto de miniaturas");

            // 2ª pasada: debe venir de la caché
            MediaCacheService.ResetHitCounts();
            var info2 = await FFmpegService.ProbeAsync(src);
            var thumbs2 = await FFmpegService.GenerateThumbnailsAsync(src, info2.DurationSeconds, 10);
            var wave2 = await FFmpegService.ComputeWaveformAsync(src, info2.DurationSeconds, 480);

            Assert(MediaCacheService.GetHitCounts() == (1, 1, 1),
                $"Se esperaban 3 aciertos de caché, hubo {MediaCacheService.GetHitCounts()}");
            Assert(Math.Abs(info1.DurationSeconds - info2.DurationSeconds) < 1e-6, "Duración cacheada distinta");
            Assert(thumbs2.Count == 10 && thumbs2.All(t => t.IsFrozen && t.PixelWidth == 192),
                "Miniaturas cacheadas inválidas o no congeladas");
            Assert(wave1 is not null && wave2 is not null && wave1.SequenceEqual(wave2),
                "La onda recuperada de caché no coincide con la original");

            // useCache: false fuerza recálculo real
            MediaCacheService.ResetHitCounts();
            _ = await FFmpegService.ProbeAsync(src, CancellationToken.None, useCache: false);
            Assert(MediaCacheService.GetHitCounts().InfoHits == 0, "useCache=false no debería leer la caché");
        });

        await RunTest("Caché se invalida sola si cambia el video (fecha de modificación o tamaño)", async () =>
        {
            string src = Path.Combine(workDir, "cache_invalida.mp4");
            File.Copy(mp4Path, src, overwrite: true);

            var info1 = await FFmpegService.ProbeAsync(src);
            string entryBefore = MediaCacheService.GetEntryDirectory(src);

            // Cambiar solo LastWriteTimeUtc (mismo tamaño)
            File.SetLastWriteTimeUtc(src, info1.DurationSeconds > 0
                ? new DateTime(2026, 5, 1, 12, 0, 0, DateTimeKind.Utc)
                : DateTime.UtcNow);
            string entryAfterTouch = MediaCacheService.GetEntryDirectory(src);
            Assert(entryAfterTouch != entryBefore, "La clave de caché debe cambiar al cambiar LastWriteTimeUtc");

            MediaCacheService.ResetHitCounts();
            var info2 = await FFmpegService.ProbeAsync(src);
            Assert(MediaCacheService.GetHitCounts().InfoHits == 0, "No debería usar caché tras cambiar fecha de modificación");
            Assert(File.Exists(Path.Combine(entryAfterTouch, "info.json")), "No se escribió caché bajo la nueva clave");
            Assert(File.Exists(Path.Combine(entryBefore, "info.json")), "La entrada antigua no debe borrarse de golpe (la limpia LRU)");

            // Cambiar también tamaño (añadir bytes al final no estropea el moov atom MP4)
            using (var fs = new FileStream(src, FileMode.Append, FileAccess.Write, FileShare.None))
            {
                fs.Write(new byte[4096]);
            }
            string entryAfterAppend = MediaCacheService.GetEntryDirectory(src);
            Assert(entryAfterAppend != entryAfterTouch, "La clave de caché debe cambiar al cambiar el tamaño");
            MediaCacheService.ResetHitCounts();
            var info3 = await FFmpegService.ProbeAsync(src);
            Assert(MediaCacheService.GetHitCounts().InfoHits == 0, "No debería usar caché tras cambiar tamaño");
            Assert(Math.Abs(info3.DurationSeconds - info1.DurationSeconds) < 0.3, "Duración incorrecta tras modificar archivo");
        });

        await RunTest("Caché corrupta (JSON roto, JPG inválido, binario truncado) se regenera sin fallar", async () =>
        {
            string src = Path.Combine(workDir, "cache_corrupta.mp4");
            File.Copy(mp4Path, src, overwrite: true);

            var info = await FFmpegService.ProbeAsync(src);
            _ = await FFmpegService.GenerateThumbnailsAsync(src, info.DurationSeconds, 8);
            _ = await FFmpegService.ComputeWaveformAsync(src, info.DurationSeconds, 480);

            string dir = MediaCacheService.GetEntryDirectory(src);

            // 1) Corromper info.json
            File.WriteAllText(Path.Combine(dir, "info.json"), "{ json roto ...");
            var recoveredInfo = await FFmpegService.ProbeAsync(src);
            Assert(Math.Abs(recoveredInfo.DurationSeconds - 12) < 0.3, "No regeneró MediaInfo tras JSON corrupto");
            Assert(MediaCacheService.TryLoadMediaInfo(src) is not null, "La entrada corrupta no fue reparada en disco");

            // 2) Corromper un JPG de miniatura
            string badThumb = Path.Combine(dir, "thumb_8_03.jpg");
            Assert(File.Exists(badThumb), "Falta miniatura para corromper en la prueba");
            File.WriteAllBytes(badThumb, new byte[] { 1, 2, 3, 4 });
            MediaCacheService.ResetHitCounts();
            var thumbs = await FFmpegService.GenerateThumbnailsAsync(src, info.DurationSeconds, 8);
            Assert(thumbs.Count == 8, "Debe devolver las 8 miniaturas regeneradas");
            Assert(MediaCacheService.GetHitCounts().ThumbHits == 0, "No debió servir miniaturas corruptas");
            MediaCacheService.ResetHitCounts();
            _ = await FFmpegService.GenerateThumbnailsAsync(src, info.DurationSeconds, 8);
            Assert(MediaCacheService.GetHitCounts().ThumbHits == 1, "Las miniaturas reparadas deben servirse desde caché");

            // 3) Corromper onda truncando el archivo
            string[] bins = Directory.GetFiles(dir, "waveform_*.bin");
            Assert(bins.Length > 0, "No existe archivo de onda cacheado");
            File.WriteAllBytes(bins[0], new byte[] { 0x52, 0x43 });
            MediaCacheService.ResetHitCounts();
            var peaks = await FFmpegService.ComputeWaveformAsync(src, info.DurationSeconds, 480);
            Assert(peaks is not null && peaks.Length == 480 && peaks.Max() > 0.9f, "No regeneró onda tras binario truncado");
            Assert(MediaCacheService.GetHitCounts().WaveformHits == 0, "No debió servir onda corrupta");
            Assert(MediaCacheService.TryLoadWaveform(src, info.DurationSeconds, 480) is not null, "Onda no reparada en disco");
        });

        await RunTest("Poda de caché respeta límite de tamaño y antigüedad (LRU)", async () =>
        {
            string oldRoot = MediaCacheService.RootDirectoryOverride!;
            string pruneRoot = Path.Combine(workDir, "cache_poda");
            MediaCacheService.RootDirectoryOverride = pruneRoot;
            try
            {
                // Entrada vieja (hace 60 días)
                string oldSrc = Path.Combine(workDir, "poda_vieja.mp4");
                File.Copy(mp4Path, oldSrc, overwrite: true);
                var infoOld = await FFmpegService.ProbeAsync(oldSrc);
                string oldDir = MediaCacheService.GetEntryDirectory(oldSrc);
                File.WriteAllText(Path.Combine(oldDir, ".access"), "");
                File.SetLastWriteTimeUtc(Path.Combine(oldDir, ".access"), DateTime.UtcNow.AddDays(-60));

                // Dos entradas recientes con relleno para superar un cupo pequeño
                string r1 = Path.Combine(workDir, "poda_reciente1.mp4");
                string r2 = Path.Combine(workDir, "poda_reciente2.mp4");
                File.Copy(mp4Path, r1, overwrite: true);
                File.Copy(mp4Path, r2, overwrite: true);
                _ = await FFmpegService.ProbeAsync(r1);
                _ = await FFmpegService.ProbeAsync(r2);
                string d1 = MediaCacheService.GetEntryDirectory(r1);
                string d2 = MediaCacheService.GetEntryDirectory(r2);
                File.WriteAllBytes(Path.Combine(d1, "filler.bin"), new byte[400_000]);
                File.WriteAllBytes(Path.Combine(d2, "filler.bin"), new byte[400_000]);
                File.WriteAllText(Path.Combine(d1, ".access"), "");
                File.SetLastWriteTimeUtc(Path.Combine(d1, ".access"), DateTime.UtcNow.AddHours(-5));
                File.WriteAllText(Path.Combine(d2, ".access"), "");
                File.SetLastWriteTimeUtc(Path.Combine(d2, ".access"), DateTime.UtcNow.AddMinutes(-5));

                await MediaCacheService.PruneAsync(maxTotalBytes: 450_000, maxAge: TimeSpan.FromDays(30));

                Assert(!Directory.Exists(oldDir), "La entrada de 60 días debió eliminarse por antigüedad");
                Assert(!Directory.Exists(d1), "La entrada menos usada (LRU) debió eliminarse para bajar del cupo");
                Assert(Directory.Exists(d2), "La entrada más reciente debe conservarse");

                // Poda sobre carpeta inexistente no lanza excepción
                MediaCacheService.RootDirectoryOverride = Path.Combine(workDir, "cache_inexistente_xyz");
                await MediaCacheService.PruneAsync();
            }
            finally
            {
                MediaCacheService.RootDirectoryOverride = oldRoot;
            }
        });

        // ==================== GPU Y FALLBACK ====================

        GpuEncoderInfo? freshGpu = null;

        await RunTest("Detección GPU mediante mini-encode real (NVENC / QSV / AMF)", async () =>
        {
            freshGpu = await GpuEncoderService.DetectFreshAsync();
            string msg = freshGpu is not null
                ? $"{freshGpu.DisplayName} ({freshGpu.Id}, pix_fmt={freshGpu.PixelFormat})"
                : "ninguna GPU compatible — se usará CPU libx264";
            Console.WriteLine($"\n   [info] Hardware detectado: {msg}");
            Console.Write("   ");

            var sessionBest = await GpuEncoderService.GetAvailableAsync();
            Assert((sessionBest is null) == (freshGpu is null), "Detección cacheada y fresca difieren");

            var qsv = GpuEncoderService.ResolveCandidate("h264_qsv");
            Assert(qsv.EncoderName == "h264_qsv", "ResolveCandidate por nombre de códec falló");
            string[] argsQsv = qsv.BuildVideoArgs(1920, 1080);
            Assert(argsQsv.Contains("h264_qsv") && argsQsv.Contains("nv12"), "Args QSV incompletos");
            Assert(Array.IndexOf(argsQsv, "-b:v") >= 0, "Args QSV deben incluir bitrate para VBR low_power");
        });

        await RunTest("ExportAsync MP4 preciso: GPU real (si hay) o CPU produce duración exacta, resolución y volumen aplicado", async () =>
        {
            string outPath = Path.Combine(workDir, "gpu_auto_preciso.mp4");
            var info = await FFmpegService.ProbeAsync(mp4Path);

            // Medir volumen medio de referencia a 100 %
            string refOut = Path.Combine(workDir, "ref_volumen_100.mp4");
            await FFmpegService.ExportAsync(
                new ExportRequest(mp4Path, refOut, 2.5, 5.75, ExportFormatKind.Mp4Precise, 100, true, info.Width, info.Height),
                null, CancellationToken.None, new ExportOptions { UseHardwareEncoding = false });
            double refDb = await MeasureMeanVolumeDbAsync(ffmpeg, refOut);

            var statusMessages = new List<string>();
            var result = await FFmpegService.ExportAsync(
                new ExportRequest(mp4Path, outPath, 2.5, 5.75, ExportFormatKind.Mp4Precise, 50, true, info.Width, info.Height),
                null, CancellationToken.None,
                new ExportOptions
                {
                    UseHardwareEncoding = true,
                    EngineStatus = new Progress<string>(m => { lock (statusMessages) statusMessages.Add(m); })
                });

            Assert(File.Exists(outPath) && new FileInfo(outPath).Length > 10000, "Salida vacía o inexistente");
            var outInfo = await FFmpegService.ProbeAsync(outPath, useCache: false);
            Assert(outInfo.VideoCodec == "h264", $"Se esperaba H.264, obtuvo {outInfo.VideoCodec}");
            Assert(outInfo.Width == info.Width && outInfo.Height == info.Height,
                $"Resolución incorrecta: {outInfo.Width}x{outInfo.Height}");
            Assert(Math.Abs(outInfo.DurationSeconds - 5.75) < 0.15, $"Duración esperada ~5.75s, obtuvo {outInfo.DurationSeconds}");
            Assert(outInfo.HasAudio, "Debe conservar audio");

            double outDb = await MeasureMeanVolumeDbAsync(ffmpeg, outPath);
            double dropDb = refDb - outDb;
            Assert(dropDb > 4.0 && dropDb < 8.0,
                $"El filtro volume=50% debe reducir ~6 dB; reducción medida {dropDb:F2} dB (ref {refDb:F2} -> out {outDb:F2})");

            Console.WriteLine($"\n   [info] Motor usado: {result.VideoEncoder} (GPU={result.UsedHardware}, fallback={result.UsedFallback}) en {result.Elapsed.TotalSeconds:F2}s; volumen -{dropDb:F1} dB");
            Console.Write("   ");

            if (freshGpu is not null)
            {
                // Forzar explícitamente el candidato detectado: debe usarlo de verdad (sin fallback)
                string forcedOut = Path.Combine(workDir, "gpu_forzada_preciso.mp4");
                var forced = await FFmpegService.ExportAsync(
                    new ExportRequest(mp4Path, forcedOut, 1.25, 3.4, ExportFormatKind.Mp4Precise, 80, true, info.Width, info.Height),
                    null, CancellationToken.None,
                    new ExportOptions { UseHardwareEncoding = true, PreferredHardwareEncoderId = freshGpu.Id });
                Assert(forced.UsedHardware && !forced.UsedFallback && forced.VideoEncoder == freshGpu.EncoderName,
                    $"Se forzó {freshGpu.EncoderName} pero devolvió {forced.VideoEncoder} (fallback={forced.UsedFallback})");
                var forcedInfo = await FFmpegService.ProbeAsync(forcedOut, useCache: false);
                Assert(Math.Abs(forcedInfo.DurationSeconds - 3.4) < 0.15, $"Duración forzada GPU incorrecta: {forcedInfo.DurationSeconds}");
            }
        });

        await RunTest("Fallback automático a libx264 si el encoder de GPU no existe (prueba determinista)", async () =>
        {
            const string fakeId = "h264_encoder_inexistente_recorta_test";
            string outPath = Path.Combine(workDir, "fallback_encoder_inexistente.mp4");

            var result = await FFmpegService.ExportAsync(
                new ExportRequest(mp4Path, outPath, 1.0, 3.25, ExportFormatKind.Mp4Precise, 100, true, 640, 360),
                null, CancellationToken.None,
                new ExportOptions { UseHardwareEncoding = true, PreferredHardwareEncoderId = fakeId });

            Assert(result.UsedFallback, "Se esperaba UsedFallback=true al fallar el encoder");
            Assert(!result.UsedHardware && result.VideoEncoder == "libx264", "El respaldo debe ser libx264");
            Assert(GpuEncoderService.IsMarkedFailing(fakeId), "El encoder fallido debe marcarse para no reintentarlo en sesión");
            Assert(File.Exists(outPath), "No se generó archivo de salida tras el fallback");

            var info = await FFmpegService.ProbeAsync(outPath, useCache: false);
            Assert(Math.Abs(info.DurationSeconds - 3.25) < 0.15, $"Duración tras fallback incorrecta: {info.DurationSeconds}");
            Assert(info.HasAudio, "El archivo tras fallback debe conservar audio");
        });

        await RunTest("Fallback automático a libx264 si hay encoder compilado pero sin GPU/driver disponible", async () =>
        {
            // Elegir un candidato real cuyo mini-encode falle en ESTA máquina (por ejemplo h264_nvenc sin GPU NVIDIA).
            // Así funciona igual en PCs con 0, 1 o varias GPUs.
            GpuEncoderInfo? unavailable = null;
            foreach (var cand in GpuEncoderService.Candidates)
            {
                if (!await CandidateMiniEncodeWorksAsync(ffmpeg, cand))
                {
                    unavailable = cand;
                    break;
                }
            }

            if (unavailable is null)
            {
                Console.WriteLine("\n   [info] Todos los candidatos de GPU funcionan en este equipo; se omite prueba por hardware ausente (cubierta por encoder inexistente).");
                Console.Write("   ");
                return;
            }

            Console.WriteLine($"\n   [info] Encoder real no disponible verificado para probar fallback: {unavailable.Id}");
            Console.Write("   ");

            string outPath = Path.Combine(workDir, "fallback_gpu_no_disponible.mp4");
            var result = await FFmpegService.ExportAsync(
                new ExportRequest(mp4Path, outPath, 2.0, 2.6, ExportFormatKind.Mp4Precise, 100, true, 640, 360),
                null, CancellationToken.None,
                new ExportOptions { UseHardwareEncoding = true, PreferredHardwareEncoderId = unavailable.Id });

            Assert(result.UsedFallback && result.VideoEncoder == "libx264",
                $"{unavailable.Id} debería haber fallado y recurrido a libx264, pero devolvió {result.VideoEncoder}");
            var info = await FFmpegService.ProbeAsync(outPath, useCache: false);
            Assert(Math.Abs(info.DurationSeconds - 2.6) < 0.15, $"Duración tras fallback por driver incorrecta: {info.DurationSeconds}");

            GpuEncoderService.ClearFailingMarks();
        });

        await RunTest("ExportOptions.UseHardwareEncoding=false fuerza CPU aunque haya GPU disponible", async () =>
        {
            string outPath = Path.Combine(workDir, "forzado_cpu.mp4");
            var result = await FFmpegService.ExportAsync(
                new ExportRequest(mp4Path, outPath, 1.0, 2.0, ExportFormatKind.Mp4Precise, 100, true, 640, 360),
                null, CancellationToken.None,
                new ExportOptions { UseHardwareEncoding = false, PreferredHardwareEncoderId = freshGpu?.Id });

            Assert(!result.UsedHardware && !result.UsedFallback && result.VideoEncoder == "libx264",
                "Con UseHardwareEncoding=false debe usarse libx264 directamente");
            Assert(File.Exists(outPath), "Archivo CPU no generado");
        });

        await RunTest("Cancelación en ruta GPU aborta al momento y NUNCA reintenta en CPU", async () =>
        {
            // Clip 1080p de 45s para que una re-codificación CPU completa tardaría muchos segundos
            string longClip = Path.Combine(workDir, "largo_45s.mp4");
            await ProcessRunner.RunAsync(ffmpeg, new[]
            {
                "-y", "-hide_banner", "-loglevel", "error",
                "-f", "lavfi", "-i", "testsrc2=size=1280x720:rate=30:duration=45",
                "-c:v", "libx264", "-preset", "ultrafast", "-crf", "20", "-pix_fmt", "yuv420p", longClip
            });

            string cancelOut = Path.Combine(workDir, "gpu_cancelada.mp4");
            using var cts = new CancellationTokenSource();
            cts.CancelAfter(TimeSpan.FromMilliseconds(300));

            string preferred = freshGpu?.Id ?? "h264_qsv";
            var sw = Stopwatch.StartNew();
            bool canceled = false;
            try
            {
                await FFmpegService.ExportAsync(
                    new ExportRequest(longClip, cancelOut, 1.0, 40.0, ExportFormatKind.Mp4Precise, 100, false, 1280, 720),
                    null, cts.Token,
                    new ExportOptions { UseHardwareEncoding = true, PreferredHardwareEncoderId = preferred });
            }
            catch (OperationCanceledException)
            {
                canceled = true;
            }
            sw.Stop();

            Assert(canceled, "Debe lanzarse OperationCanceledException al cancelar");
            Assert(!File.Exists(cancelOut), "El archivo parcial debe eliminarse al cancelar en GPU");
            Assert(sw.Elapsed < TimeSpan.FromSeconds(8),
                $"Tardó {sw.Elapsed.TotalSeconds:F1}s: parece que reintentó en CPU tras cancelar");

            await Task.Delay(400);
            var orphans = Process.GetProcessesByName("ffmpeg");
            Assert(orphans.Length == 0, $"Quedan {orphans.Length} procesos ffmpeg huérfanos tras cancelar");
        });

        Console.WriteLine();
        Console.WriteLine($"RESULTADO: {_passed} pasadas, {_failed} fallidas");
        Console.WriteLine($"Archivos de prueba en: {workDir}");
        return _failed == 0 ? 0 : 1;
    }

    private static async Task<bool> CandidateMiniEncodeWorksAsync(string ffmpeg, GpuEncoderInfo candidate)
    {
        string outFile = Path.Combine(Path.GetTempPath(), "recorta-test-enc-" + Guid.NewGuid().ToString("N") + ".mp4");
        try
        {
            var args = new List<string>
            {
                "-y", "-hide_banner", "-loglevel", "error",
                "-f", "lavfi", "-i", "testsrc=size=640x360:rate=30:duration=0.2",
                "-an", "-vf", "scale=trunc(iw/2)*2:trunc(ih/2)*2"
            };
            args.AddRange(candidate.BuildVideoArgs(640, 360));
            args.AddRange(new[] { "-frames:v", "5", outFile });
            var (code, _, _) = await ProcessRunner.RunAsync(ffmpeg, args);
            return code == 0 && File.Exists(outFile) && new FileInfo(outFile).Length > 0;
        }
        finally
        {
            try { if (File.Exists(outFile)) File.Delete(outFile); } catch { }
        }
    }

    private static async Task<double> MeasureMeanVolumeDbAsync(string ffmpeg, string path)
    {
        var psi = new ProcessStartInfo
        {
            FileName = ffmpeg,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        foreach (var a in new[] { "-hide_banner", "-i", path, "-af", "volumedetect", "-vn", "-f", "null", "NUL" })
            psi.ArgumentList.Add(a);

        using var p = Process.Start(psi)!;
        string stderr = await p.StandardError.ReadToEndAsync();
        await p.WaitForExitAsync();

        foreach (string line in stderr.Split('\n'))
        {
            int idx = line.IndexOf("mean_volume:", StringComparison.Ordinal);
            if (idx >= 0)
            {
                string val = line.Substring(idx + "mean_volume:".Length).Replace("dB", "").Trim();
                if (double.TryParse(val, NumberStyles.Float, CultureInfo.InvariantCulture, out double db))
                    return db;
            }
        }
        throw new InvalidOperationException("No se encontró mean_volume en volumedetect");
    }

    private static async Task CreateClip(string ffmpeg, string path, string seconds, bool withAudio, string format)
    {
        var args = new List<string>
        {
            "-y", "-hide_banner", "-loglevel", "error",
            "-f", "lavfi", "-i", $"testsrc=duration={seconds}:size=640x360:rate=30"
        };
        if (withAudio)
        {
            args.AddRange(new[] { "-f", "lavfi", "-i", $"sine=frequency=440:duration={seconds}" });
            args.AddRange(new[] { "-filter_complex", "[1:a]volume=0.2+0.8*abs(sin(t*2)):eval=frame[a]", "-map", "0:v", "-map", "[a]" });
        }
        else
        {
            args.AddRange(new[] { "-map", "0:v" });
        }

        if (format == "mp4")
        {
            args.AddRange(new[] { "-c:v", "libx264", "-preset", "ultrafast", "-g", "30", "-pix_fmt", "yuv420p" });
            if (withAudio) args.AddRange(new[] { "-c:a", "aac", "-shortest" });
        }
        else
        {
            args.AddRange(new[] { "-c:v", "libvpx", "-b:v", "1M", "-crf", "30", "-threads", "4" });
            if (withAudio) args.AddRange(new[] { "-c:a", "libopus", "-shortest" });
        }

        args.Add(path);
        var (code, _, tail) = await ProcessRunner.RunAsync(ffmpeg, args);
        if (code != 0) throw new Exception("Fallo al crear clip de prueba: " + string.Join(" ", tail));
    }

    private static Task TestTrimState()
    {
        var t = new TrimState();
        t.Load(10);
        Assert(t.TrimIn == 0 && t.TrimOut == 10, "Estado inicial incorrecto");

        t.SetInAt(7);
        Assert(Math.Abs(t.TrimIn - 7) < 1e-6, "SetInAt falló");

        t.SetInAt(9.95);
        Assert(Math.Abs(t.TrimIn - 9.8) < 1e-6, "Debe respetar hueco mínimo de 0.2s al marcar entrada");

        t.SetOutAt(20);
        Assert(t.TrimOut == 10, "SetOutAt debe limitarse a Duration");

        t.SetTrim(3.25, 6.75);
        Assert(Math.Abs(t.CutDuration - 3.5) < 1e-6, "CutDuration incorrecto");

        t.Reset();
        Assert(t.TrimIn == 0 && t.TrimOut == 10, "Reset debe volver al clip completo");
        return Task.CompletedTask;
    }

    private static Task TestTimeFormatter()
    {
        Assert(TimeFormatter.Format(0) == "00:00.0", "Format(0) falló");
        Assert(TimeFormatter.Format(65.34) == "01:05.3", $"Format(65.34) devolvió {TimeFormatter.Format(65.34)}");
        Assert(TimeFormatter.ChooseRulerStep(12) == 1, "Step para 12s debería ser 1");
        Assert(TimeFormatter.ChooseRulerStep(180) == 15, $"Step para 180s fue {TimeFormatter.ChooseRulerStep(180)}");
        Assert(TimeFormatter.FormatBytes(1024 * 1024) == "1.0 MB", $"FormatBytes falló: {TimeFormatter.FormatBytes(1024 * 1024)}");
        return Task.CompletedTask;
    }

    private static async Task RunTest(string name, Func<Task> test)
    {
        try
        {
            Console.Write($"[TEST] {name}... ");
            await test();
            _passed++;
            Console.WriteLine("OK");
        }
        catch (Exception ex)
        {
            _failed++;
            Console.WriteLine("FALLO");
            Console.WriteLine($"   -> {ex.Message}");
        }
    }

    private static void Assert(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
