using System.IO;
using LibVLCSharp.Shared;

namespace Recorta.Services;

public sealed class PlayerService : IDisposable
{
    private LibVLC? _libVlc;
    private MediaPlayer? _player;
    private Media? _media;
    private bool _pauseWhenReady;
    private bool _disposed;

    public MediaPlayer? NativePlayer => _player;
    public bool IsInitialized => _player is not null;

    public bool IsPlaying => _player?.IsPlaying ?? false;

    public double PositionSeconds
    {
        get
        {
            if (_player is null) return 0;
            try
            {
                long t = _player.Time;
                return t > 0 ? t / 1000.0 : 0;
            }
            catch { return 0; }
        }
    }

    public double LengthSeconds
    {
        get
        {
            if (_player is null) return 0;
            try
            {
                long len = _player.Length;
                return len > 0 ? len / 1000.0 : 0;
            }
            catch { return 0; }
        }
    }

    public event Action? PlaybackStateChanged;
    public event Action? MediaEnded;

    public void Initialize()
    {
        if (_player is not null) return;

        string? libVlcDir = LocateLibVlcDirectory();
        if (!string.IsNullOrEmpty(libVlcDir))
        {
            Core.Initialize(libVlcDir);
        }
        else
        {
            Core.Initialize();
        }

        _libVlc = new LibVLC("--no-video-title-show", "--no-osd", "--no-sub-autodetect-file");
        _player = new MediaPlayer(_libVlc);

        _player.Playing += (_, _) =>
        {
            System.Windows.Application.Current?.Dispatcher.BeginInvoke(new Action(() =>
            {
                if (_disposed || _player is null) return;

                if (_pauseWhenReady)
                {
                    _pauseWhenReady = false;
                    try
                    {
                        _player.Pause();
                        _player.Time = 0;
                    }
                    catch { }
                }

                PlaybackStateChanged?.Invoke();
            }));
        };

        _player.Paused += (_, _) => NotifyState();
        _player.Stopped += (_, _) => NotifyState();
        _player.EndReached += (_, _) =>
        {
            System.Windows.Application.Current?.Dispatcher.BeginInvoke(new Action(() =>
            {
                if (_disposed) return;
                PlaybackStateChanged?.Invoke();
                MediaEnded?.Invoke();
            }));
        };
    }

    private static string? LocateLibVlcDirectory()
    {
        string arch = System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture switch
        {
            System.Runtime.InteropServices.Architecture.Arm64 => "win-arm64",
            System.Runtime.InteropServices.Architecture.X86 => "win-x86",
            _ => "win-x64",
        };

        string baseDir = AppContext.BaseDirectory;
        string[] candidates =
        {
            Path.Combine(baseDir, "libvlc", arch),
            Path.Combine(baseDir, "runtimes", arch, "native"),
            baseDir
        };

        foreach (string dir in candidates)
        {
            if (File.Exists(Path.Combine(dir, "libvlc.dll"))) return dir;
        }

        return null;
    }

    private void NotifyState()
    {
        System.Windows.Application.Current?.Dispatcher.BeginInvoke(new Action(() =>
        {
            if (!_disposed) PlaybackStateChanged?.Invoke();
        }));
    }

    public void Load(string filePath, bool pauseAtStart = true)
    {
        Initialize();
        StopInternal();

        _media?.Dispose();
        _media = new Media(_libVlc!, new Uri(Path.GetFullPath(filePath), UriKind.Absolute));
        _pauseWhenReady = pauseAtStart;

        try
        {
            _player!.Media = _media;
            _player.Play();
        }
        catch
        {
            _pauseWhenReady = false;
            throw;
        }

        PlaybackStateChanged?.Invoke();
    }

    public void Play()
    {
        if (_player?.Media is null) return;
        _pauseWhenReady = false;
        _player.Play();
        PlaybackStateChanged?.Invoke();
    }

    public void Pause()
    {
        if (_player?.Media is null) return;
        _pauseWhenReady = false;
        _player.Pause();
        PlaybackStateChanged?.Invoke();
    }

    public void TogglePlay()
    {
        if (_player?.Media is null) return;
        if (_player.IsPlaying) Pause();
        else Play();
    }

    public void SeekSeconds(double seconds)
    {
        if (_player?.Media is null) return;
        try
        {
            long ms = (long)Math.Round(Math.Max(0, seconds) * 1000);
            _player.Time = ms;
        }
        catch { }
    }

    public void SetVolumePercent(double percent)
    {
        if (_player is null) return;
        try
        {
            _player.Volume = (int)Math.Clamp(Math.Round(percent), 0, 200);
        }
        catch { }
    }

    private void StopInternal()
    {
        if (_player is null) return;
        try
        {
            if (_player.Media is not null) _player.Stop();
        }
        catch { }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _pauseWhenReady = false;
        try
        {
            StopInternal();
            if (_player is not null) _player.Media = null;
        }
        catch { }
        _media?.Dispose();
        _player?.Dispose();
        _libVlc?.Dispose();
        _media = null;
        _player = null;
        _libVlc = null;
    }
}
