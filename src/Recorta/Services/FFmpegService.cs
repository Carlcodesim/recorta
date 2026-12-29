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

    public static async Task<MediaInfo> ProbeAsync(
        string filePath,
        CancellationToken cancellationToken = default,
        bool useCache = true)
    {
        if (useCache)
        {
            MediaInfo? cached = MediaCacheService.TryLoadMediaInfo(filePath);
            if (cached is not null) return cached;
        }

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

        var info = new MediaInfo(filePath, duration, width, height, videoCodec, audioCodec, size, fps);
        if (useCache) MediaCacheService.SaveMediaInfo(info);
        return info;
    }

    public static async Task<List<BitmapImage>> GenerateThumbnailsAsync(
        string inputPath,
        double duration,
        int count,
        IProgress<int>? completedCount = null,
        CancellationToken cancellationToken = default,
        bool useCache = true)
    {
        count = Math.Clamp(count, 4, 24);

        if (useCache)
        {
            List<BitmapImage>? cached = MediaCacheService.TryLoadThumbnails(inputPath, duration, count);
            if (cached is not null)
            {
                completedCount?.Report(count);
                return cached;
            }
        }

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
            if (useCache)
            {
                MediaCacheService.SaveThumbnails(inputPath, duration, count, results);
            }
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
        CancellationToken cancellationToken = default,
        bool useCache = true)
    {
        buckets = Math.Max(16, buckets);

        if (useCache)
        {
            float[]? cached = MediaCacheService.TryLoadWaveform(inputPath, duration, buckets);
            if (cached is not null) return cached;
        }

        string ffmpeg = FfmpegPath;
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

        if (maxPeak > 0)
        {
            float scale = 1f / maxPeak;
            for (int i = 0; i < peaks.Length; i++)
            {
                peaks[i] = Math.Clamp(peaks[i] * scale, 0f, 1f);
            }
        }

        if (useCache) MediaCacheService.SaveWaveform(inputPath, duration, buckets, peaks);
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

    public static async Task<ExportResult> ExportAsync(
        ExportRequest request,
        IProgress<double>? progress = null,
        CancellationToken cancellationToken = default,
        ExportOptions? options = null)
    {
        if (request.DurationSeconds < 0.05)
            throw new ArgumentException("El fragmento seleccionado es demasiado corto.");

        string ffmpeg = FfmpegPath;
        string inv(double v) => v.ToString("0.###", CultureInfo.InvariantCulture);
        var sw = Stopwatch.StartNew();

        var baseArgs = new List<string>
        {
            "-y", "-hide_banner", "-nostats",
            "-progress", "pipe:1",
            "-ss", inv(request.StartSeconds),
            "-i", request.InputPath,
            "-t", inv(request.DurationSeconds),
            "-map", "0:v:0", "-map", "0:a?", "-sn", "-dn",
            "-max_muxing_queue_size", "1024"
        };

        if (request.Format == ExportFormatKind.Mp4FastCopy)
        {
            var copyVideo = new List<string>();
            if (request.HasAudio) copyVideo.AddRange(new[] { "-c", "copy" });
            else copyVideo.AddRange(new[] { "-c:v", "copy", "-an" });

            await RunExportOnceAsync(ffmpeg, baseArgs, copyVideo,
                new[] { "-movflags", "+faststart", request.OutputPath },
                request.OutputPath, request.DurationSeconds, progress, cancellationToken).ConfigureAwait(false);
            return new ExportResult("copy", false, false, sw.Elapsed);
        }

        if (request.Format == ExportFormatKind.Webm)
        {
            var webmVideo = new List<string>
            {
                "-c:v", "libvpx", "-b:v", "1M", "-crf", "30", "-threads", "4", "-pix_fmt", "yuv420p"
            };
            if (request.HasAudio)
            {
                webmVideo.AddRange(new[] { "-af", "volume=" + inv(request.VolumePercent / 100.0), "-c:a", "libopus", "-b:a", "96k" });
            }
            else
            {
                webmVideo.Add("-an");
            }

            await RunExportOnceAsync(ffmpeg, baseArgs, webmVideo,
                new[] { request.OutputPath },
                request.OutputPath, request.DurationSeconds, progress, cancellationToken).ConfigureAwait(false);
            return new ExportResult("libvpx", false, false, sw.Elapsed);
        }

        if (request.Format != ExportFormatKind.Mp4Precise)
            throw new ArgumentOutOfRangeException(nameof(request.Format));

        string[] cpuAudio = request.HasAudio
            ? new[] { "-af", "volume=" + inv(request.VolumePercent / 100.0), "-c:a", "aac", "-b:a", "128k" }
            : new[] { "-an" };
        string[] mp4Tail = { "-movflags", "+faststart", request.OutputPath };

        var cpuVideo = new List<string>
        {
            "-c:v", "libx264", "-preset", "veryfast", "-crf", "23",
            "-pix_fmt", "yuv420p",
            "-vf", "scale=trunc(iw/2)*2:trunc(ih/2)*2"
        };
        cpuVideo.AddRange(cpuAudio);

        // Selección de encoder por hardware (solo MP4 preciso).
        GpuEncoderInfo? gpu = null;
        bool useGpu = options?.UseHardwareEncoding ?? true;
        if (useGpu)
        {
            if (!string.IsNullOrWhiteSpace(options?.PreferredHardwareEncoderId))
            {
                string id = options.PreferredHardwareEncoderId.Trim();
                if (!GpuEncoderService.IsMarkedFailing(id) && !GpuEncoderService.IsMarkedFailing(ResolveCandidateId(id)))
                {
                    gpu = GpuEncoderService.ResolveCandidate(id);
                }
            }
            else
            {
                try
                {
                    gpu = await GpuEncoderService.GetAvailableAsync().WaitAsync(cancellationToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch
                {
                    gpu = null;
                }

                if (gpu is not null && GpuEncoderService.IsMarkedFailing(gpu.Id)) gpu = null;
            }
        }

        if (gpu is not null)
        {
            int width = request.Width;
            int height = request.Height;
            if (width <= 0 || height <= 0)
            {
                var cachedInfo = MediaCacheService.TryLoadMediaInfo(request.InputPath);
                if (cachedInfo is not null)
                {
                    width = cachedInfo.Width;
                    height = cachedInfo.Height;
                }
            }

            options?.EngineStatus?.Report("GPU · " + gpu.ShortName);
            var gpuVideo = new List<string>(gpu.BuildVideoArgs(width, height));
            gpuVideo.AddRange(cpuAudio);

            try
            {
                await RunExportOnceAsync(ffmpeg, baseArgs, gpuVideo, mp4Tail,
                    request.OutputPath, request.DurationSeconds, progress, cancellationToken).ConfigureAwait(false);

                progress?.Report(1.0);
                return new ExportResult(gpu.EncoderName, true, false, sw.Elapsed);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception)
            {
                // Jamás reintentar en CPU si el usuario canceló la exportación.
                if (cancellationToken.IsCancellationRequested)
                    throw new OperationCanceledException(cancellationToken);

                GpuEncoderService.MarkAsFailing(gpu.Id);
                options?.EngineStatus?.Report("CPU · libx264");
                progress?.Report(0);
            }

            await RunExportOnceAsync(ffmpeg, baseArgs, cpuVideo, mp4Tail,
                request.OutputPath, request.DurationSeconds, progress, cancellationToken).ConfigureAwait(false);

            progress?.Report(1.0);
            return new ExportResult("libx264", false, true, sw.Elapsed);
        }

        options?.EngineStatus?.Report("CPU · libx264");
        await RunExportOnceAsync(ffmpeg, baseArgs, cpuVideo, mp4Tail,
            request.OutputPath, request.DurationSeconds, progress, cancellationToken).ConfigureAwait(false);

        progress?.Report(1.0);
        return new ExportResult("libx264", false, false, sw.Elapsed);
    }

    private static string ResolveCandidateId(string idOrCodec)
        => GpuEncoderService.ResolveCandidate(idOrCodec).Id;

    private static async Task RunExportOnceAsync(
        string ffmpeg,
        List<string> baseArgs,
        List<string> codecAndFilterArgs,
        string[] tailArgs,
        string outputPath,
        double durationSeconds,
        IProgress<double>? progress,
        CancellationToken cancellationToken)
    {
        var args = new List<string>(baseArgs.Count + codecAndFilterArgs.Count + tailArgs.Length);
        args.AddRange(baseArgs);
        args.AddRange(codecAndFilterArgs);
        args.AddRange(tailArgs);

        try { if (File.Exists(outputPath)) File.Delete(outputPath); } catch { }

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
                            double ratio = Math.Clamp(elapsed / durationSeconds, 0, 0.995);
                            progress?.Report(ratio);
                        }
                    }
                    return Task.CompletedTask;
                },
                cancellationToken: cancellationToken).ConfigureAwait(false);

            if (exitCode != 0)
            {
                string detail = string.Join(" ", errTail).Trim();
                if (detail.Length > 400) detail = detail.Substring(detail.Length - 400);
                throw new InvalidOperationException(
                    string.IsNullOrEmpty(detail)
                        ? $"El codificador terminó con código de error {exitCode}."
                        : $"No se pudo codificar el video: {detail}");
            }

            var info = new FileInfo(outputPath);
            if (!info.Exists || info.Length == 0)
            {
                throw new InvalidOperationException("FFmpeg no generó el archivo de salida.");
            }
        }
        catch
        {
            // Limpiar cualquier archivo incompleto (cancelación o error del encoder).
            try { if (File.Exists(outputPath)) File.Delete(outputPath); } catch { }
            throw;
        }
    }
}
