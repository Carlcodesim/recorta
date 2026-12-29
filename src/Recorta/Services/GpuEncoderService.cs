using System.Collections.Concurrent;
using System.Globalization;
using System.IO;
using System.Threading;

namespace Recorta.Services;

/// <summary>
/// Encoder H.264 por hardware verificado en la GPU real del equipo.
/// </summary>
public sealed record GpuEncoderInfo(
    string Id,
    string EncoderName,
    string DisplayName,
    string ShortName,
    string PixelFormat,
    bool ResolutionDependentBitrate,
    string[] QualityArgs)
{
    /// <summary>
    /// Construye los argumentos de vídeo para FFmpeg (incluye -c:v y -pix_fmt).
    /// </summary>
    public string[] BuildVideoArgs(int width, int height)
    {
        var args = new List<string> { "-c:v", EncoderName };
        args.AddRange(QualityArgs);

        if (ResolutionDependentBitrate)
        {
            double w = width > 0 ? width : 1920;
            double h = height > 0 ? height : 1080;
            // Referencia: 8 Mbps para 1920x1080, escalado lineal por número de píxeles (limitado 2–30 Mbps).
            double mbps = Math.Clamp(8.0 * (w * h) / (1920.0 * 1080.0), 2.0, 30.0);
            int target = (int)Math.Round(mbps, MidpointRounding.AwayFromZero);
            int max = target * 2;
            args.AddRange(new[]
            {
                "-b:v", target.ToString(CultureInfo.InvariantCulture) + "M",
                "-maxrate", max.ToString(CultureInfo.InvariantCulture) + "M"
            });
        }

        args.AddRange(new[] { "-pix_fmt", PixelFormat });
        return args.ToArray();
    }
}

public static class GpuEncoderService
{
    private static readonly Lazy<Task<GpuEncoderInfo?>> CachedBest =
        new(() => DetectBestAsync(CancellationToken.None), LazyThreadSafetyMode.ExecutionAndPublication);

    private static readonly ConcurrentDictionary<string, bool> SessionFailed =
        new(StringComparer.OrdinalIgnoreCase);

    // Orden de preferencia: NVENC -> QSV (VDEnc low_power) -> QSV clásico (sin VDEnc) -> AMF.
    private static readonly GpuEncoderInfo[] KnownCandidates =
    {
        new(
            "h264_nvenc",
            "h264_nvenc",
            "NVIDIA NVENC",
            "NVIDIA NVENC",
            "yuv420p",
            false,
            new[] { "-preset", "p4", "-tune", "hq", "-rc", "vbr", "-cq", "23", "-b:v", "0" }),
        new(
            "h264_qsv",
            "h264_qsv",
            "Intel Quick Sync",
            "Intel QSV",
            "nv12",
            true,
            new[] { "-low_power", "1", "-rc", "vbr", "-preset", "veryfast" }),
        new(
            "h264_qsv_classic",
            "h264_qsv",
            "Intel Quick Sync",
            "Intel QSV",
            "nv12",
            false,
            new[] { "-rc", "cqp", "-q:v", "26", "-preset", "veryfast" }),
        new(
            "h264_amf",
            "h264_amf",
            "AMD AMF",
            "AMD AMF",
            "yuv420p",
            false,
            new[] { "-quality", "speed", "-rc", "cqp", "-qp_i", "23", "-qp_p", "23" }),
    };

    public static IReadOnlyList<GpuEncoderInfo> Candidates => KnownCandidates;

    /// <summary>
    /// Devuelve el mejor encoder por hardware disponible, detectado una sola vez por sesión
    /// mediante un mini-encode real (no basta con que el binario liste el encoder).
    /// </summary>
    public static Task<GpuEncoderInfo?> GetAvailableAsync()
    {
        return CachedBest.Value;
    }

    /// <summary>
    /// Ejecuta la detección sin reutilizar ni modificar la caché de sesión. Útil en pruebas.
    /// </summary>
    public static Task<GpuEncoderInfo?> DetectFreshAsync(CancellationToken cancellationToken = default)
        => DetectBestAsync(cancellationToken);

    public static GpuEncoderInfo? TryGetCached()
    {
        return CachedBest.IsValueCreated && CachedBest.Value.IsCompletedSuccessfully
            ? CachedBest.Value.Result
            : null;
    }

    /// <summary>
    /// Busca un candidato conocido por Id ("h264_qsv_classic") o por nombre de códec ("h264_qsv").
    /// Si el id no existe en la lista conocida, crea un candidato sintético para probarlo igualmente
    /// (útil para simular un encoder inexistente/fallido y verificar el fallback a CPU).
    /// </summary>
    public static GpuEncoderInfo ResolveCandidate(string idOrCodecName)
    {
        var exact = KnownCandidates.FirstOrDefault(c =>
            string.Equals(c.Id, idOrCodecName, StringComparison.OrdinalIgnoreCase));
        if (exact is not null) return exact;

        var byCodec = KnownCandidates.FirstOrDefault(c =>
            string.Equals(c.EncoderName, idOrCodecName, StringComparison.OrdinalIgnoreCase));
        if (byCodec is not null) return byCodec;

        return new GpuEncoderInfo(
            idOrCodecName,
            idOrCodecName,
            idOrCodecName,
            idOrCodecName,
            "yuv420p",
            false,
            new[] { "-preset", "veryfast" });
    }

    public static void MarkAsFailing(string encoderId) => SessionFailed[encoderId] = true;

    public static bool IsMarkedFailing(string encoderId) => SessionFailed.ContainsKey(encoderId);

    public static void ClearFailingMarks() => SessionFailed.Clear();

    private static async Task<GpuEncoderInfo?> DetectBestAsync(CancellationToken cancellationToken)
    {
        try
        {
            string? binDir = FFmpegService.FindBinDirectory();
            if (binDir is null) return null;
            string ffmpeg = Path.Combine(binDir, "ffmpeg.exe");

            var (code, stdOut, _) = await ProcessRunner.RunAsync(
                ffmpeg, new[] { "-hide_banner", "-encoders" }, cancellationToken: cancellationToken);
            if (code != 0) return null;

            var compiled = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (string line in stdOut.Split('\n'))
            {
                string trimmed = line.Trim();
                if (trimmed.Length < 8) continue;
                string[] parts = trimmed.Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length >= 2) compiled.Add(parts[1]);
            }

            var toProbe = KnownCandidates
                .Where(c => compiled.Contains(c.EncoderName) && !IsMarkedFailing(c.Id))
                .ToArray();
            if (toProbe.Length == 0) return null;

            using var timeoutCts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeoutCts.Token);

            var probeTasks = toProbe.Select(c => ProbeOneAsync(ffmpeg, c, linked.Token)).ToArray();
            var results = await Task.WhenAll(probeTasks);

            for (int i = 0; i < toProbe.Length; i++)
            {
                if (results[i]) return toProbe[i];
            }
            return null;
        }
        catch
        {
            return null;
        }
    }

    private static async Task<bool> ProbeOneAsync(string ffmpeg, GpuEncoderInfo candidate, CancellationToken ct)
    {
        string outFile = Path.Combine(Path.GetTempPath(), $"recorta-gpu-probe-{Guid.NewGuid():N}.mp4");
        try
        {
            var args = new List<string>
            {
                "-y", "-hide_banner", "-loglevel", "error",
                "-f", "lavfi", "-i", "testsrc=size=640x360:rate=30:duration=0.3",
                "-an",
                "-vf", "scale=trunc(iw/2)*2:trunc(ih/2)*2"
            };
            args.AddRange(candidate.BuildVideoArgs(640, 360));
            args.AddRange(new[] { "-frames:v", "8", outFile });

            var (exitCode, _, _) = await ProcessRunner.RunAsync(ffmpeg, args, cancellationToken: ct);
            return exitCode == 0 && File.Exists(outFile) && new FileInfo(outFile).Length > 0;
        }
        catch
        {
            return false;
        }
        finally
        {
            try { if (File.Exists(outFile)) File.Delete(outFile); } catch { }
        }
    }
}
