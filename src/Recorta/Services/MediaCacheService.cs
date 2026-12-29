using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Windows.Media.Imaging;
using Recorta.Models;

namespace Recorta.Services;

/// <summary>
/// Caché en disco para miniaturas, onda de audio y metadatos de video.
///
/// La carpeta de cada entrada se deriva de SHA-256(ruta + tamaño + fecha de modificación),
/// de modo que si el archivo cambia en disco la caché anterior deja de coincidir sola
/// y las entradas antiguas se limpian automáticamente por antigüedad/espacio.
/// Todas las escrituras son atómicas (archivo temporal + mover) y cualquier error de E/S
/// se ignora para nunca impedir que el usuario abra su video.
/// </summary>
public static class MediaCacheService
{
    private const string CacheVersion = "v1";
    private const uint WaveformMagic = 0x31435752; // "RCW1"
    private const int ThumbWidth = 192;
    private const int ThumbHeight = 108;

    private static readonly ConcurrentDictionary<string, SemaphoreSlim> EntryLocks =
        new(StringComparer.OrdinalIgnoreCase);

    private static readonly SemaphoreSlim PruneLock = new(1, 1);

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = false
    };

    private static long _infoHits;
    private static long _thumbHits;
    private static long _waveformHits;

    public static (long InfoHits, long ThumbHits, long WaveformHits) GetHitCounts()
        => (Interlocked.Read(ref _infoHits), Interlocked.Read(ref _thumbHits), Interlocked.Read(ref _waveformHits));

    public static void ResetHitCounts()
    {
        Interlocked.Exchange(ref _infoHits, 0);
        Interlocked.Exchange(ref _thumbHits, 0);
        Interlocked.Exchange(ref _waveformHits, 0);
    }

    /// <summary>
    /// Permite redirigir la caché (por ejemplo en pruebas automatizadas). Null = carpeta por defecto.
    /// </summary>
    public static string? RootDirectoryOverride { get; set; }

    public static string GetRootDirectory()
    {
        return RootDirectoryOverride ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Recorta", "cache");
    }

    public static string GetEntryDirectory(string filePath)
    {
        string full = Path.GetFullPath(filePath);
        long size = 0;
        long mtimeTicks = 0;
        try
        {
            var fi = new FileInfo(full);
            if (fi.Exists)
            {
                size = fi.Length;
                mtimeTicks = fi.LastWriteTimeUtc.Ticks;
            }
        }
        catch { }

        string raw = $"{full.ToUpperInvariant()}|{size.ToString(CultureInfo.InvariantCulture)}|{mtimeTicks.ToString(CultureInfo.InvariantCulture)}";
        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(raw));
        string hex = Convert.ToHexString(hash).Substring(0, 32).ToLowerInvariant();
        return Path.Combine(GetRootDirectory(), CacheVersion, hex);
    }

    public static SemaphoreSlim GetEntryLock(string filePath)
    {
        string dir = GetEntryDirectory(filePath);
        return EntryLocks.GetOrAdd(dir, _ => new SemaphoreSlim(1, 1));
    }

    #region MediaInfo

    public static MediaInfo? TryLoadMediaInfo(string filePath)
    {
        try
        {
            string dir = GetEntryDirectory(filePath);
            string path = Path.Combine(dir, "info.json");
            if (!File.Exists(path)) return null;

            var info = JsonSerializer.Deserialize<MediaInfo>(File.ReadAllText(path), JsonOptions);
            if (info is null || info.DurationSeconds <= 0 || !double.IsFinite(info.DurationSeconds) ||
                info.Width <= 0 || info.Height <= 0 || string.IsNullOrEmpty(info.FilePath)) return null;

            if (!string.Equals(Path.GetFullPath(info.FilePath), Path.GetFullPath(filePath), StringComparison.OrdinalIgnoreCase))
                return null;

            TouchAccess(dir);
            Interlocked.Increment(ref _infoHits);
            return info;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Debug.WriteLine("Cache info read failed: " + ex.Message);
            return null;
        }
    }

    public static void SaveMediaInfo(MediaInfo info)
    {
        try
        {
            string dir = GetEntryDirectory(info.FilePath);
            Directory.CreateDirectory(dir);
            string json = JsonSerializer.Serialize(info, JsonOptions);
            WriteAtomic(Path.Combine(dir, "info.json"), json);
            TouchAccess(dir);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Debug.WriteLine("Cache info write failed: " + ex.Message);
        }
    }

    #endregion

    #region Thumbnails

    private sealed record ThumbsManifest(int Count, double DurationSeconds, int Width, int Height);

    public static List<BitmapImage>? TryLoadThumbnails(string filePath, double duration, int count)
    {
        try
        {
            string dir = GetEntryDirectory(filePath);
            string manifestPath = Path.Combine(dir, $"thumbs_{count}.json");
            if (!File.Exists(manifestPath)) return null;

            var manifest = JsonSerializer.Deserialize<ThumbsManifest>(File.ReadAllText(manifestPath), JsonOptions);
            if (manifest is null || manifest.Count != count ||
                manifest.Width != ThumbWidth || manifest.Height != ThumbHeight ||
                Math.Abs(manifest.DurationSeconds - duration) > 0.05)
            {
                return null;
            }

            var list = new List<BitmapImage>(count);
            for (int i = 0; i < count; i++)
            {
                string jpg = ThumbFilePath(dir, count, i);
                if (!File.Exists(jpg) || new FileInfo(jpg).Length == 0) return null;

                var bmp = new BitmapImage();
                bmp.BeginInit();
                bmp.CacheOption = BitmapCacheOption.OnLoad;
                bmp.DecodePixelWidth = ThumbWidth;
                bmp.UriSource = new Uri(jpg, UriKind.Absolute);
                bmp.EndInit();
                bmp.Freeze();
                list.Add(bmp);
            }

            TouchAccess(dir);
            Interlocked.Increment(ref _thumbHits);
            return list;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Debug.WriteLine("Cache thumbs read failed: " + ex.Message);
            return null;
        }
    }

    public static void SaveThumbnails(string filePath, double duration, int count, IList<BitmapImage?> bitmaps)
    {
        try
        {
            // Si no están todas, no escribir el manifiesto para no marcar la caché como completa.
            if (bitmaps.Count != count || bitmaps.Any(b => b is null)) return;

            string dir = GetEntryDirectory(filePath);
            Directory.CreateDirectory(dir);
            string manifestFile = Path.Combine(dir, $"thumbs_{count}.json");

            // Quitar primero el manifiesto previo: solo se publica de nuevo cuando todos los JPG están escritos.
            try { if (File.Exists(manifestFile)) File.Delete(manifestFile); } catch { }

            for (int i = 0; i < count; i++)
            {
                SaveBitmapJpeg(bitmaps[i]!, ThumbFilePath(dir, count, i));
            }

            var manifest = new ThumbsManifest(count, duration, ThumbWidth, ThumbHeight);
            string json = JsonSerializer.Serialize(manifest, JsonOptions);
            WriteAtomic(Path.Combine(dir, $"thumbs_{count}.json"), json);
            TouchAccess(dir);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Debug.WriteLine("Cache thumbs write failed: " + ex.Message);
        }
    }

    private static string ThumbFilePath(string dir, int count, int index)
        => Path.Combine(dir, $"thumb_{count}_{index:D2}.jpg");

    private static void SaveBitmapJpeg(BitmapSource bmp, string path)
    {
        string tmp = MakeTempPath(path);
        try
        {
            var enc = new JpegBitmapEncoder { QualityLevel = 85 };
            enc.Frames.Add(BitmapFrame.Create(bmp));
            using (var fs = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                enc.Save(fs);
            }
            File.Move(tmp, path, overwrite: true);
        }
        finally
        {
            try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
        }
    }

    #endregion

    #region Waveform

    public static float[]? TryLoadWaveform(string filePath, double duration, int buckets)
    {
        try
        {
            string dir = GetEntryDirectory(filePath);
            string path = WaveformFilePath(dir, duration, buckets);
            long expectedBytes = 8L + (long)buckets * sizeof(float);
            if (!File.Exists(path) || new FileInfo(path).Length != expectedBytes) return null;

            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            using var br = new BinaryReader(fs);
            if (br.ReadUInt32() != WaveformMagic) return null;
            int storedBuckets = br.ReadInt32();
            if (storedBuckets != buckets) return null;

            var peaks = new float[buckets];
            for (int i = 0; i < buckets; i++)
            {
                peaks[i] = br.ReadSingle();
            }

            TouchAccess(dir);
            Interlocked.Increment(ref _waveformHits);
            return peaks;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Debug.WriteLine("Cache waveform read failed: " + ex.Message);
            return null;
        }
    }

    public static void SaveWaveform(string filePath, double duration, int buckets, float[] peaks)
    {
        try
        {
            if (peaks.Length != buckets) return;
            string dir = GetEntryDirectory(filePath);
            Directory.CreateDirectory(dir);
            string path = WaveformFilePath(dir, duration, buckets);
            string tmp = MakeTempPath(path);

            try
            {
                using (var fs = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None))
                using (var bw = new BinaryWriter(fs))
                {
                    bw.Write(WaveformMagic);
                    bw.Write(buckets);
                    for (int i = 0; i < peaks.Length; i++) bw.Write(peaks[i]);
                }
                File.Move(tmp, path, overwrite: true);
                TouchAccess(dir);
            }
            finally
            {
                try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Debug.WriteLine("Cache waveform write failed: " + ex.Message);
        }
    }

    private static string WaveformFilePath(string dir, double duration, int buckets)
        => Path.Combine(dir, $"waveform_{buckets}_{duration.ToString("0.00", CultureInfo.InvariantCulture)}.bin");

    #endregion

    #region Maintenance

    public static async Task PruneAsync(
        long maxTotalBytes = 300L * 1024 * 1024,
        TimeSpan? maxAge = null,
        CancellationToken cancellationToken = default)
    {
        bool lockTaken = false;
        try
        {
            lockTaken = await PruneLock.WaitAsync(0, cancellationToken).ConfigureAwait(false);
            if (!lockTaken) return;

            TimeSpan ageLimit = maxAge ?? TimeSpan.FromDays(30);
            string versionDir = Path.Combine(GetRootDirectory(), CacheVersion);
            if (!Directory.Exists(versionDir)) return;

            await Task.Run(() =>
            {
                var now = DateTime.UtcNow;
                var entries = new List<(string Dir, DateTime LastUsed, long Size)>();
                long total = 0;

                foreach (string dir in Directory.EnumerateDirectories(versionDir))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    try
                    {
                        long size = 0;
                        foreach (string f in Directory.EnumerateFiles(dir))
                        {
                            var fi = new FileInfo(f);
                            string name = fi.Name;
                            if (name.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase) &&
                                now - fi.LastWriteTimeUtc > TimeSpan.FromHours(1))
                            {
                                try { fi.Delete(); } catch { }
                                continue;
                            }
                            size += fi.Length;
                        }

                        string marker = Path.Combine(dir, ".access");
                        DateTime lastUsed = File.Exists(marker)
                            ? new FileInfo(marker).LastWriteTimeUtc
                            : new DirectoryInfo(dir).LastWriteTimeUtc;

                        if (now - lastUsed > ageLimit)
                        {
                            try { Directory.Delete(dir, recursive: true); continue; } catch { }
                        }

                        entries.Add((dir, lastUsed, size));
                        total += size;
                    }
                    catch { }
                }

                if (total > maxTotalBytes)
                {
                    foreach (var item in entries.OrderBy(e => e.LastUsed))
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        if (total <= maxTotalBytes) break;
                        try
                        {
                            Directory.Delete(item.Dir, recursive: true);
                            total -= item.Size;
                        }
                        catch { }
                    }
                }
            }, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            Debug.WriteLine("Cache prune failed: " + ex.Message);
        }
        finally
        {
            if (lockTaken) PruneLock.Release();
        }
    }

    private static void TouchAccess(string dir)
    {
        try
        {
            File.WriteAllText(Path.Combine(dir, ".access"), "");
        }
        catch { }
    }

    private static string MakeTempPath(string target)
        => target + "." + Guid.NewGuid().ToString("N") + ".tmp";

    private static void WriteAtomic(string path, string content)
    {
        string tmp = MakeTempPath(path);
        try
        {
            File.WriteAllText(tmp, content, Encoding.UTF8);
            File.Move(tmp, path, overwrite: true);
        }
        finally
        {
            try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
        }
    }

    #endregion
}
