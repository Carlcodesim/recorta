using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Net.Http;
using System.Text.Json;
using System.Windows.Media.Imaging;
using Recorta.Models;

namespace Recorta.Services;

public static class FFmpegService
{
    private const string DownloadUrl = "https://github.com/GyanD/codexffmpeg/releases/download/9.1/ffmpeg-9.1-essentials_build.zip";
    private const int WaveformSampleRate = 4000;

    private static string? _cachedBinDir;

    public static string? FindBinDirectory()
    {
        if (_cachedBinDir is not null && IsValidBinDir(_cachedBinDir)) return _cachedBinDir;

        foreach (string dir in CandidateDirectories())
        {
            if (IsValidBinDir(dir))
            {
                _cachedBinDir = dir;
                return dir;
            }
        }

        return null;
    }

    private static IEnumerable<string> CandidateDirectories()
    {
        yield return Path.Combine(AppContext.BaseDirectory, "ffmpeg");
        yield return Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Recorta", "ffmpeg");

        // Desarrollo: buscar tools/ffmpeg subiendo desde el ejecutable o el directorio actual
        foreach (string start in new[] { AppContext.BaseDirectory, Directory.GetCurrentDirectory() })
        {
            var dir = new DirectoryInfo(start);
            for (int i = 0; i < 8 && dir is not null; i++, dir = dir.Parent)
            {
                yield return Path.Combine(dir.FullName, "tools", "ffmpeg");
            }
        }

        string? pathEnv = Environment.GetEnvironmentVariable("PATH");
        if (!string.IsNullOrEmpty(pathEnv))
        {
            foreach (string entry in pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
            {
                string trimmed = entry.Trim('"');
                if (!string.IsNullOrWhiteSpace(trimmed)) yield return trimmed;
            }
        }
    }

    private static bool IsValidBinDir(string dir)
    {
        try
        {
            return File.Exists(Path.Combine(dir, "ffmpeg.exe")) &&
                   File.Exists(Path.Combine(dir, "ffprobe.exe"));
        }
        catch
        {
            return false;
        }
    }

    public static string FfmpegPath
    {
        get
        {
            string? dir = FindBinDirectory() ?? throw new FileNotFoundException("No se encontró ffmpeg.exe.");
            return Path.Combine(dir, "ffmpeg.exe");
        }
    }

    public static string FfprobePath
    {
        get
        {
            string? dir = FindBinDirectory() ?? throw new FileNotFoundException("No se encontró ffprobe.exe.");
            return Path.Combine(dir, "ffprobe.exe");
        }
    }

    public static async Task<string> EnsureAvailableAsync(
        IProgress<string>? progress = null,
        CancellationToken cancellationToken = default)
    {
        string? existing = FindBinDirectory();
        if (existing is not null) return existing;

        string destDir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Recorta", "ffmpeg");
        Directory.CreateDirectory(destDir);

        string tempDir = Path.Combine(Path.GetTempPath(), "recorta-ffmpeg-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);

        try
        {
            string zipPath = Path.Combine(tempDir, "ffmpeg.zip");
            progress?.Report("Descargando motor de video (solo la primera vez)…");

            using var http = new HttpClient { Timeout = TimeSpan.FromMinutes(20) };
            using (var response = await http.GetAsync(DownloadUrl, HttpCompletionOption.ResponseHeadersRead, cancellationToken))
            {
                response.EnsureSuccessStatusCode();
                long? total = response.Content.Headers.ContentLength;

                await using var input = await response.Content.ReadAsStreamAsync(cancellationToken);
                await using var output = new FileStream(zipPath, FileMode.Create, FileAccess.Write, FileShare.None);

                byte[] buffer = new byte[1024 * 128];
                long readTotal = 0;
                int read;
                int lastPercent = -1;
                while ((read = await input.ReadAsync(buffer, cancellationToken)) > 0)
                {
                    await output.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
                    readTotal += read;
                    if (total is > 0)
                    {
                        int pct = (int)(readTotal * 100 / total.Value);
                        if (pct != lastPercent && pct % 5 == 0)
                        {
                            lastPercent = pct;
                            progress?.Report($"Descargando motor de video… {pct}%");
                        }
                    }
                }
            }

            cancellationToken.ThrowIfCancellationRequested();
            progress?.Report("Instalando FFmpeg…");

            await Task.Run(() =>
            {
                using var archive = ZipFile.OpenRead(zipPath);
                foreach (var entry in archive.Entries)
                {
                    if (entry.Name is "ffmpeg.exe" or "ffprobe.exe" &&
                        entry.FullName.Replace('\\', '/').Contains("/bin/", StringComparison.OrdinalIgnoreCase))
                    {
                        string target = Path.Combine(destDir, entry.Name);
                        entry.ExtractToFile(target, overwrite: true);
                    }
                }
            }, cancellationToken);

            _cachedBinDir = destDir;
            if (!IsValidBinDir(destDir))
            {
                throw new InvalidOperationException("La descarga de FFmpeg no contiene los ejecutables esperados.");
            }

            progress?.Report("Motor de video listo");
            return destDir;
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    public static async Task<MediaInfo> ProbeAsync(string filePath, CancellationToken cancellationToken = default)
    {
        string ffprobe = FfprobePath;
        var args = new[]
        {
            "-v", "error",
            "-print_format", "json",
            "-show_format",
            "-show_streams",
            filePath
        };

        var (exitCode, stdOut, errTail) = await ProcessRunner.RunAsync(ffprobe, args, cancellationToken: cancellationToken);
        if (exitCode != 0)
        {
            throw new InvalidOperationException("No se pudo leer la información del video. " + string.Join(" ", errTail));
        }

        using var doc = JsonDocument.Parse(stdOut);
        var root = doc.RootElement;

        double duration = 0;
        if (root.TryGetProperty("format", out var format) &&
            format.TryGetProperty("duration", out var durProp))
        {
            double.TryParse(durProp.ToString(), NumberStyles.Float, CultureInfo.InvariantCulture, out duration);
        }

        long size = 0;
        if (root.TryGetProperty("format", out var fmt2) &&
            fmt2.TryGetProperty("size", out var sizeProp))
        {
            long.TryParse(sizeProp.ToString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out size);
        }
        if (size == 0 && File.Exists(filePath)) size = new FileInfo(filePath).Length;

        int width = 0, height = 0;
        string videoCodec = "";
        string? audioCodec = null;
        double fps = 0;

        if (root.TryGetProperty("streams", out var streams) && streams.ValueKind == JsonValueKind.Array)
        {
            foreach (var stream in streams.EnumerateArray())
            {
                string type = stream.TryGetProperty("codec_type", out var ct) ? ct.GetString() ?? "" : "";

                if (duration <= 0 &&
                    stream.TryGetProperty("duration", out var sDur) &&
                    double.TryParse(sDur.ToString(), NumberStyles.Float, CultureInfo.InvariantCulture, out double sd) &&
                    sd > duration)
                {
                    duration = sd;
                }

                if (type == "video" && width == 0)
                {
                    videoCodec = stream.TryGetProperty("codec_name", out var vc) ? vc.GetString() ?? "" : "";
                    if (stream.TryGetProperty("width", out var w)) width = w.GetInt32();
                    if (stream.TryGetProperty("height", out var h)) height = h.GetInt32();
                    if (stream.TryGetProperty("avg_frame_rate", out var fpsProp))
                    {
                        string[] parts = (fpsProp.GetString() ?? "0/1").Split('/');
                        if (parts.Length == 2 &&
                            double.TryParse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out double num) &&
                            double.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out double den) &&
                            den > 0)
                        {
                            fps = num / den;
                        }
                    }
                }
                else if (type == "audio" && audioCodec is null)
                {
                    audioCodec = stream.TryGetProperty("codec_name", out var ac) ? ac.GetString() ?? "audio" : "audio";
                }
            }
        }

        if (duration <= 0 || !double.IsFinite(duration))
        {
            throw new InvalidOperationException("No se pudo determinar la duración de este video.");
        }

        return new MediaInfo(filePath, duration, width, height, videoCodec, audioCodec, size, fps);
    }

    public static async Task<List<BitmapImage>> GenerateThumbnailsAsync(
        string inputPath,
        double duration,
        int count,
        IProgress<int>? completedCount = null,
        CancellationToken cancellationToken = default)
    {
        count = Math.Clamp(count, 4, 24);
        string ffmpeg = FfmpegPath;
        string tempDir = Path.Combine(Path.GetTempPath(), "recorta-thumbs-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);

        var results = new BitmapImage?[count];
        using var semaphore = new SemaphoreSlim(4);
        int completed = 0;

        try
        {
            var tasks = Enumerable.Range(0, count).Select(async i =>
            {
                await semaphore.WaitAsync(cancellationToken);
                try
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    double t = Math.Clamp((i + 0.5) / count * duration, 0, Math.Max(0, duration - 0.05));
                    string outFile = Path.Combine(tempDir, $"thumb_{i:D2}.jpg");

                    var args = new[]
                    {
                        "-v", "error",
                        "-ss", t.ToString("F3", CultureInfo.InvariantCulture),
                        "-i", inputPath,
                        "-an", "-sn",
                        "-frames:v", "1",
                        "-vf", "scale=192:108:force_original_aspect_ratio=increase,crop=192:108",
                        "-threads", "1",
                        "-q:v", "4",
                        "-y", outFile
                    };

                    var (exitCode, _, _) = await ProcessRunner.RunAsync(ffmpeg, args, cancellationToken: cancellationToken);
                    if (exitCode == 0 && File.Exists(outFile))
                    {
                        var bmp = new BitmapImage();
                        bmp.BeginInit();
                        bmp.CacheOption = BitmapCacheOption.OnLoad;
                        bmp.DecodePixelWidth = 192;
                        bmp.UriSource = new Uri(outFile, UriKind.Absolute);
                        bmp.EndInit();
                        bmp.Freeze();
                        results[i] = bmp;
                    }

                    int done = Interlocked.Increment(ref completed);
                    completedCount?.Report(done);
                }
                finally
                {
                    semaphore.Release();
                }
            });

            await Task.WhenAll(tasks);
            return results.Where(b => b is not null).Select(b => b!).ToList();
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    public static async Task<float[]?> ComputeWaveformAsync(
        string inputPath,
        double duration,
        int buckets = 480,
        CancellationToken cancellationToken = default)
    {
        string ffmpeg = FfmpegPath;
        buckets = Math.Max(16, buckets);
        float[] peaks = new float[buckets];

        var psi = new ProcessStartInfo
        {
            FileName = ffmpeg,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };

        string[] args =
        {
            "-v", "error",
            "-i", inputPath,
            "-vn", "-sn",
            "-ac", "1",
            "-ar", WaveformSampleRate.ToString(CultureInfo.InvariantCulture),
            "-f", "s16le",
            "pipe:1"
        };
        foreach (var a in args) psi.ArgumentList.Add(a);

        using var process = new Process { StartInfo = psi };
        process.Start();
        try { process.StandardInput.Close(); } catch { }

        using var reg = cancellationToken.Register(() =>
        {
            try { if (!process.HasExited) process.Kill(entireProcessTree: true); } catch { }
        });

        double expectedSamples = Math.Max(1.0, duration * WaveformSampleRate);
        long sampleIndex = 0;
        byte pendingByte = 0;
        bool hasPendingByte = false;

        var stderrTask = Task.Run(async () =>
        {
            string? l;
            int lines = 0;
            while (lines < 20 && (l = await process.StandardError.ReadLineAsync()) is not null) lines++;
        }, CancellationToken.None);

        try
        {
            Stream stream = process.StandardOutput.BaseStream;
            byte[] buffer = new byte[16384];
            int read;
            while ((read = await stream.ReadAsync(buffer, 0, buffer.Length, cancellationToken)) > 0)
            {
                int offset = 0;
                if (hasPendingByte && read >= 1)
                {
                    short sample = (short)(pendingByte | (buffer[0] << 8));
                    AddPeak(peaks, ref sampleIndex, sample, expectedSamples);
                    hasPendingByte = false;
                    offset = 1;
                }

                int limit = read - ((read - offset) % 2);
                for (int i = offset; i < limit; i += 2)
                {
                    short sample = (short)(buffer[i] | (buffer[i + 1] << 8));
                    AddPeak(peaks, ref sampleIndex, sample, expectedSamples);
                }

                if (limit < read)
                {
                    pendingByte = buffer[read - 1];
                    hasPendingByte = true;
                }
            }

            await process.WaitForExitAsync(cancellationToken);
            await stderrTask;

            if (process.ExitCode != 0) return null;
        }
        catch (OperationCanceledException)
        {
            try { if (!process.HasExited) process.Kill(entireProcessTree: true); } catch { }
            throw;
        }

        float maxPeak = 0;
        foreach (float p in peaks) if (p > maxPeak) maxPeak = p;

        if (maxPeak <= 0) return peaks;

        float scale = 1f / maxPeak;
        for (int i = 0; i < peaks.Length; i++)
        {
            peaks[i] = Math.Clamp(peaks[i] * scale, 0f, 1f);
        }
        return peaks;
    }

    private static void AddPeak(float[] peaks, ref long sampleIndex, short sample, double expectedSamples)
    {
        long idx = sampleIndex++;
        int bucket = (int)Math.Min(peaks.Length - 1, (double)idx * peaks.Length / expectedSamples);
        if (bucket < 0) return;
        float amp = Math.Abs((int)sample) / 32768f;
        if (amp > peaks[bucket]) peaks[bucket] = amp;
    }

    public static async Task ExportAsync(
        ExportRequest request,
        IProgress<double>? progress = null,
        CancellationToken cancellationToken = default)
    {
        if (request.DurationSeconds < 0.05)
            throw new ArgumentException("El fragmento seleccionado es demasiado corto.");

        string ffmpeg = FfmpegPath;
        string inv(double v) => v.ToString("0.###", CultureInfo.InvariantCulture);

        var args = new List<string>
        {
            "-y", "-hide_banner", "-nostats",
            "-progress", "pipe:1",
            "-ss", inv(request.StartSeconds),
            "-i", request.InputPath,
            "-t", inv(request.DurationSeconds),
            "-map", "0:v:0", "-map", "0:a?", "-sn", "-dn",
            "-max_muxing_queue_size", "1024"
        };

        switch (request.Format)
        {
            case ExportFormatKind.Mp4Precise:
                args.AddRange(new[]
                {
                    "-c:v", "libx264", "-preset", "veryfast", "-crf", "23", "-pix_fmt", "yuv420p"
                });
                if (request.HasAudio)
                {
                    args.AddRange(new[] { "-af", "volume=" + inv(request.VolumePercent / 100.0), "-c:a", "aac", "-b:a", "128k" });
                }
                else
                {
                    args.Add("-an");
                }
                args.AddRange(new[] { "-movflags", "+faststart", request.OutputPath });
                break;

            case ExportFormatKind.Mp4FastCopy:
                if (request.HasAudio)
                {
                    args.AddRange(new[] { "-c", "copy" });
                }
                else
                {
                    args.AddRange(new[] { "-c:v", "copy", "-an" });
                }
                args.AddRange(new[] { "-movflags", "+faststart", request.OutputPath });
                break;

            case ExportFormatKind.Webm:
                args.AddRange(new[] { "-c:v", "libvpx", "-b:v", "1M", "-crf", "30", "-threads", "4", "-pix_fmt", "yuv420p" });
                if (request.HasAudio)
                {
                    args.AddRange(new[] { "-af", "volume=" + inv(request.VolumePercent / 100.0), "-c:a", "libopus", "-b:a", "96k" });
                }
                else
                {
                    args.Add("-an");
                }
                args.Add(request.OutputPath);
                break;

            default:
                throw new ArgumentOutOfRangeException(nameof(request.Format));
        }

        if (File.Exists(request.OutputPath))
        {
            try { File.Delete(request.OutputPath); } catch { }
        }

        try
        {
            var (exitCode, _, errTail) = await ProcessRunner.RunAsync(
                ffmpeg,
                args,
                onStdOutLine: line =>
                {
                    if (line.StartsWith("out_time=", StringComparison.Ordinal))
                    {
                        string value = line.Substring("out_time=".Length).Trim();
                        string[] parts = value.Split(':');
                        if (parts.Length == 3 &&
                            double.TryParse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out double h) &&
                            double.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out double m) &&
                            double.TryParse(parts[2], NumberStyles.Float, CultureInfo.InvariantCulture, out double s))
                        {
                            double elapsed = h * 3600 + m * 60 + s;
                            double ratio = Math.Clamp(elapsed / request.DurationSeconds, 0, 0.995);
                            progress?.Report(ratio);
                        }
                    }
                    return Task.CompletedTask;
                },
                cancellationToken: cancellationToken);

            if (exitCode != 0)
            {
                string detail = string.Join(" ", errTail).Trim();
                if (detail.Length > 400) detail = detail.Substring(detail.Length - 400);
                throw new InvalidOperationException(
                    string.IsNullOrEmpty(detail)
                        ? $"El codificador terminó con código de error {exitCode}."
                        : $"No se pudo codificar el video: {detail}");
            }

            var info = new FileInfo(request.OutputPath);
            if (!info.Exists || info.Length == 0)
            {
                throw new InvalidOperationException("FFmpeg no generó el archivo de salida.");
            }

            progress?.Report(1.0);
        }
        catch (OperationCanceledException)
        {
            try { if (File.Exists(request.OutputPath)) File.Delete(request.OutputPath); } catch { }
            throw;
        }
    }
}
