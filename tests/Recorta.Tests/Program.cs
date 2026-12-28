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

        Console.WriteLine($"Directorio de pruebas: {workDir}");

        await RunTest("TrimState respeta límites y hueco mínimo", TestTrimState);
        await RunTest("TimeFormatter formatea tiempos y reglas", TestTimeFormatter);

        string ffmpeg = FFmpegService.FfmpegPath;
        Console.WriteLine($"FFmpeg: {ffmpeg}");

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

        Console.WriteLine();
        Console.WriteLine($"RESULTADO: {_passed} pasadas, {_failed} fallidas");
        Console.WriteLine($"Archivos de prueba en: {workDir}");
        return _failed == 0 ? 0 : 1;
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
