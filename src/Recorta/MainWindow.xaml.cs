using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.Win32;
using Recorta.Controls;
using Recorta.Models;
using Recorta.Services;

namespace Recorta;

public partial class MainWindow : Window
{
    private enum StatusKind { Normal, Busy, Success, Error }

    private readonly TrimState _trim = new();
    private readonly PlayerService _player = new();
    private readonly DispatcherTimer _timer;
    private readonly DispatcherTimer _timelinePreviewThrottle;

    private MediaInfo? _mediaInfo;
    private CancellationTokenSource? _loadCts;
    private CancellationTokenSource? _exportCts;
    private bool _isExporting;
    private int _loadGeneration;
    private bool _userInitiatedPlay;
    private bool _updatingSlider;
    private bool _playerReady;
    private double _lastUiPosition;
    private DateTime _lastUserSeekAt = DateTime.MinValue;
    private string _lastTrimEdge = "in";
    private string? _lastExportedFile;
    private string? _initialFilePending;

    public string? InitialFilePath
    {
        get => _initialFilePending;
        set => _initialFilePending = value;
    }

    public MainWindow()
    {
        InitializeComponent();

        FormatComboBox.ItemsSource = ExportFormatOption.All;
        FormatComboBox.SelectedIndex = 0;
        UpdateFormatHint();

        _trim.Changed += OnTrimChanged;
        HookTimelineEvents();

        _timer = new DispatcherTimer(DispatcherPriority.Render)
        {
            Interval = TimeSpan.FromMilliseconds(40)
        };
        _timer.Tick += Timer_Tick;

        _timelinePreviewThrottle = new DispatcherTimer(DispatcherPriority.Render)
        {
            Interval = TimeSpan.FromMilliseconds(75)
        };
        _timelinePreviewThrottle.Tick += (_, _) =>
        {
            _timelinePreviewThrottle.Stop();
            if (_playerReady && _mediaInfo is not null)
            {
                SeekPreviewFrame(_pendingHandlePreviewTime);
            }
        };

        Loaded += Window_Loaded;
        Closed += Window_Closed;
    }

    private async void Window_Loaded(object sender, RoutedEventArgs e)
    {
        try
        {
            _player.Initialize();
            _player.PlaybackStateChanged += Player_PlaybackStateChanged;
            _player.MediaEnded += Player_MediaEnded;
            VideoView.MediaPlayer = _player.NativePlayer;
            _player.SetVolumePercent(VolumeSlider.Value);
            _playerReady = true;
            _timer.Start();
        }
        catch (Exception ex)
        {
            ShowError("No se pudo iniciar el motor de reproducción de Windows: " + ex.Message);
            SetStatus("Error de reproducción", StatusKind.Error);
            return;
        }

        if (FFmpegService.FindBinDirectory() is not null)
        {
            StartGpuDetectionBackground();
            _ = MediaCacheService.PruneAsync();
        }

        string? toOpen = InitialFilePath;
        InitialFilePath = null;
        if (!string.IsNullOrEmpty(toOpen) && File.Exists(toOpen))
        {
            await LoadFileAsync(toOpen);
        }
    }

    private int _gpuDetectionStarted;
    private GpuEncoderInfo? _gpuEncoder;

    private void StartGpuDetectionBackground()
    {
        if (Interlocked.CompareExchange(ref _gpuDetectionStarted, 1, 0) != 0) return;

        _ = Task.Run(async () =>
        {
            try
            {
                var gpu = await GpuEncoderService.GetAvailableAsync().ConfigureAwait(false);
                await Dispatcher.InvokeAsync(() =>
                {
                    _gpuEncoder = gpu;
                    UpdateFormatHint();
                });
            }
            catch
            {
                // Sin GPU o sin encoder de hardware: se usa CPU automáticamente.
            }
        });
    }

    private void Window_Closed(object? sender, EventArgs e)
    {
        _timer.Stop();
        _loadCts?.Cancel();
        _exportCts?.Cancel();
        _loadCts?.Dispose();
        _exportCts?.Dispose();

        if (VideoView.MediaPlayer is not null) VideoView.MediaPlayer = null;
        _player.Dispose();
    }

    private void HookTimelineEvents()
    {
        Timeline.SeekRequested += t =>
        {
            if (_isExporting) return;
            SeekTo(t);
        };

        Timeline.TrimChanging += (trimIn, trimOut) =>
        {
            if (_isExporting) return;
            _trim.SetTrim(trimIn, trimOut);
            string? mode = Timeline.ActiveDragMode;
            if (mode == "in") _lastTrimEdge = "in";
            else if (mode == "out") _lastTrimEdge = "out";

            if (mode == "in") ScheduleHandlePreview(_trim.TrimIn);
            else if (mode == "out") ScheduleHandlePreview(_trim.TrimOut);
        };

        Timeline.TrimCommitted += (trimIn, trimOut) =>
        {
            _trim.SetTrim(trimIn, trimOut);
            double target = _lastTrimEdge == "out" ? _trim.TrimOut : _trim.TrimIn;
            _timelinePreviewThrottle.Stop();
            if (_mediaInfo is not null) SeekTo(target);
        };
    }

    private double _pendingHandlePreviewTime;

    private void ScheduleHandlePreview(double time)
    {
        _pendingHandlePreviewTime = time;
        if (!_timelinePreviewThrottle.IsEnabled) _timelinePreviewThrottle.Start();
    }

    private void SeekPreviewFrame(double time)
    {
        _player.SeekSeconds(time);
        _lastUiPosition = time;
        _lastUserSeekAt = DateTime.UtcNow;
        UpdateTimeUI(time);
    }

    #region Loading

    private async void OpenButton_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog
        {
            Title = "Abrir video",
            Filter = "Archivos de video|*.mp4;*.mov;*.mkv;*.webm;*.avi;*.m4v;*.wmv;*.flv;*.ts;*.mpeg;*.mpg;*.ogv;*.m2ts|Todos los archivos|*.*",
            CheckFileExists = true,
            Multiselect = false
        };

        if (dialog.ShowDialog() == true)
        {
            await LoadFileAsync(dialog.FileName);
        }
    }

    public async Task LoadFileAsync(string filePath)
    {
        if (_isExporting) return;
        if (!File.Exists(filePath))
        {
            ShowError("No se encontró el archivo seleccionado.");
            return;
        }

        int gen = ++_loadGeneration;
        _loadCts?.Cancel();
        _loadCts = new CancellationTokenSource();
        CancellationToken ct = _loadCts.Token;

        ClearError();
        SuccessPanel.Visibility = Visibility.Collapsed;
        ProgressPanel.Visibility = Visibility.Collapsed;

        _userInitiatedPlay = false;
        _player.Pause();
        UpdatePlayIcon(false);

        ProjectNameText.Text = Path.GetFileNameWithoutExtension(filePath);
        ProjectNameText.ToolTip = filePath;
        MetaSizeText.Text = "—";
        MetaDurationText.Text = "00:00.0";
        TimeTotalText.Text = "00:00.0";
        TimeNowText.Text = "00:00.0";

        _mediaInfo = null;
        _trim.Clear();
        _lastUiPosition = 0;

        Timeline.Duration = 0;
        Timeline.TrimIn = 0;
        Timeline.TrimOut = 0;
        Timeline.CurrentTime = 0;
        Timeline.Thumbnails = null;
        Timeline.Peaks = null;
        Timeline.HasAudio = true;
        Timeline.AudioMessage = "";
        Timeline.PlaceholderText = "Leyendo información del video…";
        Timeline.IsEnabled = false;
        TimelineLoadingText.Text = "";
        SetMediaControlsEnabled(false);

        SetStatus("Cargando video…", StatusKind.Busy);

        try
        {
            await FFmpegService.EnsureAvailableAsync(
                new Progress<string>(msg =>
                {
                    if (gen == _loadGeneration) TimelineLoadingText.Text = msg;
                }), ct);

            StartGpuDetectionBackground();

            var info = await FFmpegService.ProbeAsync(filePath, ct);
            if (gen != _loadGeneration) return;

            _mediaInfo = info;
            _trim.Load(info.DurationSeconds);
            _lastUiPosition = 0;

            MetaDurationText.Text = TimeFormatter.Format(info.DurationSeconds);
            MetaSizeText.Text = info.FormattedSize;
            TimeTotalText.Text = TimeFormatter.Format(info.DurationSeconds);
            ProjectNameText.ToolTip = $"{filePath}\n{info.Width}×{info.Height} · {info.VideoCodec.ToUpperInvariant()}" +
                                      (info.HasAudio ? $" + {info.AudioCodec!.ToUpperInvariant()}" : " · sin audio");

            EmptyStatePanel.Visibility = Visibility.Collapsed;
            VideoView.Visibility = Visibility.Visible;
            VideoView.UpdateLayout();

            // Esperar a que el HWND de VideoView esté creado antes de reproducir en VLC
            await Dispatcher.InvokeAsync(() => { }, DispatcherPriority.Render);
            if (gen != _loadGeneration) return;

            _player.SetVolumePercent(VolumeSlider.Value);
            _player.Load(filePath, pauseAtStart: true);
            UpdatePlayIcon(false);

            Timeline.PlaceholderText = "Generando miniaturas…";
            Timeline.IsEnabled = true;
            SetMediaControlsEnabled(true);
            SetStatus("Listo", StatusKind.Normal);

            int thumbCount = Math.Clamp((int)Math.Round((Timeline.ActualWidth > 200 ? Timeline.ActualWidth : 900) / 88), 8, 22);
            TimelineLoadingText.Text = "Preparando línea de tiempo…";
            _ = LoadTimelineVisualsAsync(filePath, info, gen, thumbCount, ct);
        }
        catch (OperationCanceledException)
        {
            // Carga reemplazada por otra
        }
        catch (Exception ex)
        {
            if (gen != _loadGeneration) return;
            ResetToEmpty();
            ShowError("No se pudo abrir este video. Asegúrate de que sea un archivo de video válido.\nDetalle: " + ex.Message);
            SetStatus("Error al abrir", StatusKind.Error);
        }
    }

    private async Task LoadTimelineVisualsAsync(string filePath, MediaInfo info, int gen, int count, CancellationToken ct)
    {
        int finishedTasks = 0;

        void MarkTaskDone()
        {
            if (Interlocked.Increment(ref finishedTasks) == 2)
            {
                Dispatcher.BeginInvoke(new Action(() =>
                {
                    if (gen == _loadGeneration) TimelineLoadingText.Text = "";
                }));
            }
        }

        var thumbsTask = Task.Run(async () =>
        {
            try
            {
                var thumbs = await FFmpegService.GenerateThumbnailsAsync(info.FilePath, info.DurationSeconds, count,
                    new Progress<int>(done =>
                    {
                        if (gen == _loadGeneration)
                            Dispatcher.BeginInvoke(new Action(() =>
                            {
                                if (gen == _loadGeneration && finishedTasks < 2)
                                    TimelineLoadingText.Text = $"Generando miniaturas ({done}/{count})…";
                            }));
                    }), ct);

                if (gen != _loadGeneration) return;
                await Dispatcher.InvokeAsync(() =>
                {
                    if (gen != _loadGeneration) return;
                    Timeline.Thumbnails = thumbs.Cast<ImageSource>().ToList();
                });
            }
            catch (OperationCanceledException) { }
            catch { }
            finally
            {
                MarkTaskDone();
            }
        }, ct);

        var waveTask = Task.Run(async () =>
        {
            try
            {
                if (!info.HasAudio)
                {
                    await Dispatcher.InvokeAsync(() =>
                    {
                        if (gen != _loadGeneration) return;
                        Timeline.HasAudio = false;
                        Timeline.AudioMessage = "Sin pista de audio";
                        Timeline.Peaks = null;
                    });
                    return;
                }

                float[]? peaks = await FFmpegService.ComputeWaveformAsync(info.FilePath, info.DurationSeconds, 480, ct);
                if (gen != _loadGeneration) return;

                await Dispatcher.InvokeAsync(() =>
                {
                    if (gen != _loadGeneration) return;
                    if (peaks is not null)
                    {
                        Timeline.HasAudio = true;
                        Timeline.AudioMessage = "";
                        Timeline.Peaks = peaks;
                    }
                    else
                    {
                        Timeline.AudioMessage = "Vista de audio no disponible";
                    }
                });
            }
            catch (OperationCanceledException) { }
            catch
            {
                if (gen == _loadGeneration)
                {
                    await Dispatcher.InvokeAsync(() =>
                    {
                        if (gen == _loadGeneration) Timeline.AudioMessage = "Vista de audio no disponible";
                    });
                }
            }
            finally
            {
                MarkTaskDone();
            }
        }, ct);

        await Task.WhenAll(thumbsTask, waveTask);
    }

    private void ResetToEmpty()
    {
        _mediaInfo = null;
        _trim.Clear();
        VideoView.Visibility = Visibility.Collapsed;
        EmptyStatePanel.Visibility = Visibility.Visible;
        ProjectNameText.Text = "Sin video cargado";
        ProjectNameText.ToolTip = null;
        MetaDurationText.Text = "00:00.0";
        MetaSizeText.Text = "—";
        TimeNowText.Text = "00:00.0";
        TimeTotalText.Text = "00:00.0";
        Timeline.Duration = 0;
        Timeline.Thumbnails = null;
        Timeline.Peaks = null;
        Timeline.PlaceholderText = "Carga un video para ver sus fotogramas y audio";
        Timeline.AudioMessage = "";
        TimelineLoadingText.Text = "";
        Timeline.IsEnabled = false;
        SetMediaControlsEnabled(false);
        UpdatePlayIcon(false);
    }

    private void SetMediaControlsEnabled(bool enabled)
    {
        bool usable = enabled && _mediaInfo is not null && !_isExporting;
        PlayButton.IsEnabled = usable;
        SeekSlider.IsEnabled = usable;
        SetInButton.IsEnabled = usable;
        SetOutButton.IsEnabled = usable;
        ResetTrimButton.IsEnabled = usable;
        VolumeSlider.IsEnabled = !_isExporting;
        FormatComboBox.IsEnabled = !_isExporting;
        ExportButton.IsEnabled = usable || _isExporting;
        Timeline.IsEnabled = usable;
    }

    #endregion

    #region Playback

    private void Timer_Tick(object? sender, EventArgs e)
    {
        if (_mediaInfo is null || _isExporting) return;

        if (_player.IsPlaying)
        {
            double pos = _player.PositionSeconds;
            if (pos < 0) pos = 0;

            // Evitar retrocesos visuales justo después de un salto manual mientras VLC procesa el seek
            bool justSought = (DateTime.UtcNow - _lastUserSeekAt).TotalMilliseconds < 200;
            if (justSought && Math.Abs(pos - _lastUiPosition) > 0.4)
            {
                return;
            }

            if (_userInitiatedPlay && pos >= _trim.TrimOut - 0.01)
            {
                _userInitiatedPlay = false;
                _player.Pause();
                _player.SeekSeconds(_trim.TrimOut);
                SeekPreviewFrame(_trim.TrimOut);
                UpdatePlayIcon(false);
                return;
            }

            _lastUiPosition = pos;
            if (!Timeline.IsScrubbing) UpdateTimeUI(pos);
        }
    }

    private void Player_PlaybackStateChanged()
    {
        UpdatePlayIcon(_player.IsPlaying);
    }

    private void Player_MediaEnded()
    {
        _userInitiatedPlay = false;
        UpdatePlayIcon(false);
        if (_mediaInfo is not null) SeekTo(_trim.TrimIn);
    }

    private void TogglePlay()
    {
        if (_mediaInfo is null || _isExporting) return;
        ClearError();

        if (_player.IsPlaying)
        {
            _userInitiatedPlay = false;
            _player.Pause();
            UpdatePlayIcon(false);
            return;
        }

        double pos = _lastUiPosition;
        if (pos >= _trim.TrimOut - 0.05 || pos < _trim.TrimIn - 0.02)
        {
            SeekTo(_trim.TrimIn);
        }

        _userInitiatedPlay = true;
        _player.Play();
        UpdatePlayIcon(true);
    }

    private void SeekTo(double seconds)
    {
        if (_mediaInfo is null) return;
        double clamped = Math.Clamp(seconds, 0, _mediaInfo.DurationSeconds);
        _player.SeekSeconds(clamped);
        SeekPreviewFrame(clamped);
    }

    private void UpdateTimeUI(double current)
    {
        TimeNowText.Text = TimeFormatter.Format(current);
        Timeline.SetCurrentValue(Controls.TimelineControl.CurrentTimeProperty, current);
        if (_mediaInfo is { DurationSeconds: > 0 } && !_updatingSlider)
        {
            _updatingSlider = true;
            SeekSlider.Value = Math.Clamp(current / _mediaInfo.DurationSeconds * 1000, 0, 1000);
            _updatingSlider = false;
        }
    }

    private void UpdatePlayIcon(bool playing)
    {
        PlayIcon.Data = Geometry.Parse(playing ? "M 6 5 H 10 V 19 H 6 Z M 14 5 H 18 V 19 H 14 Z" : "M 8 5 L 19 12 L 8 19 Z");
    }

    private void PlayButton_Click(object sender, RoutedEventArgs e) => TogglePlay();

    private void SeekSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_updatingSlider || _mediaInfo is null || _isExporting || !IsLoaded) return;
        SeekTo(SeekSlider.Value / 1000.0 * _mediaInfo.DurationSeconds);
    }

    private void VolumeSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (VolumeLabel is null) return;
        VolumeLabel.Text = $"{(int)Math.Round(VolumeSlider.Value)}%";
        _player.SetVolumePercent(VolumeSlider.Value);
    }

    #endregion

    #region Trim

    private void OnTrimChanged()
    {
        InLabel.Text = TimeFormatter.Format(_trim.TrimIn);
        OutLabel.Text = TimeFormatter.Format(_trim.TrimOut);
        DurLabel.Text = TimeFormatter.Format(_trim.CutDuration);
        Timeline.Duration = _trim.Duration;
        Timeline.SetCurrentValue(Controls.TimelineControl.TrimInProperty, _trim.TrimIn);
        Timeline.SetCurrentValue(Controls.TimelineControl.TrimOutProperty, _trim.TrimOut);
    }

    private void MarkIn()
    {
        if (_mediaInfo is null || _isExporting) return;
        _trim.SetInAt(_lastUiPosition);
        SeekTo(_trim.TrimIn);
    }

    private void MarkOut()
    {
        if (_mediaInfo is null || _isExporting) return;
        _trim.SetOutAt(_lastUiPosition);
        SeekTo(_trim.TrimOut);
    }

    private void SetInButton_Click(object sender, RoutedEventArgs e) => MarkIn();
    private void SetOutButton_Click(object sender, RoutedEventArgs e) => MarkOut();
    private void ResetTrimButton_Click(object sender, RoutedEventArgs e) => _trim.Reset();

    #endregion

    #region Format & Export

    private void FormatComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (FormatHintText is null) return;
        UpdateFormatHint();
    }

    private void UpdateFormatHint()
    {
        if (FormatComboBox.SelectedItem is ExportFormatOption opt && FormatHintText is not null)
        {
            if (opt.Kind == ExportFormatKind.Mp4Precise && _gpuEncoder is not null)
            {
                FormatHintText.Text = opt.Hint + $"\nAceleración GPU activa ({_gpuEncoder.ShortName}).";
            }
            else
            {
                FormatHintText.Text = opt.Hint;
            }
        }
    }

    private async void ExportButton_Click(object sender, RoutedEventArgs e)
    {
        if (_isExporting)
        {
            _exportCts?.Cancel();
            ProgressText.Text = "Cancelando exportación…";
            return;
        }

        if (_mediaInfo is null) return;
        if (_trim.CutDuration < 0.2)
        {
            ShowError("El fragmento seleccionado es demasiado corto (mínimo 0.2 s).");
            return;
        }

        if (FormatComboBox.SelectedItem is not ExportFormatOption opt) return;

        string baseName = Path.GetFileNameWithoutExtension(_mediaInfo.FilePath);
        var dialog = new SaveFileDialog
        {
            Title = "Guardar video recortado",
            Filter = opt.DialogFilter,
            DefaultExt = "." + opt.Extension,
            AddExtension = true,
            FileName = baseName + "_recorte." + opt.Extension,
            InitialDirectory = Path.GetDirectoryName(_mediaInfo.FilePath)
        };

        if (dialog.ShowDialog() != true) return;

        string outputPath = dialog.FileName;
        string inputPath = _mediaInfo.FilePath;
        if (string.Equals(Path.GetFullPath(outputPath), Path.GetFullPath(inputPath), StringComparison.OrdinalIgnoreCase))
        {
            ShowError("El archivo de salida no puede ser el mismo que el video original. Elige otro nombre.");
            return;
        }

        double start = _trim.TrimIn;
        double duration = _trim.CutDuration;
        double vol = VolumeSlider.Value;
        bool hasAudio = _mediaInfo.HasAudio;
        int srcWidth = _mediaInfo.Width;
        int srcHeight = _mediaInfo.Height;

        _userInitiatedPlay = false;
        _player.Pause();
        UpdatePlayIcon(false);

        _isExporting = true;
        _exportCts = new CancellationTokenSource();
        ClearError();
        SuccessPanel.Visibility = Visibility.Collapsed;
        ProgressPanel.Visibility = Visibility.Collapsed;

        SetMediaControlsEnabled(false);
        OpenTopButton.IsEnabled = false;
        OpenEmptyButton.IsEnabled = false;
        ExportButton.IsEnabled = true;
        ExportButton.Content = "Cancelar exportación";

        try
        {
            await FFmpegService.EnsureAvailableAsync(
                new Progress<string>(m => ProgressText.Text = m), _exportCts.Token);

            ProgressPanel.Visibility = Visibility.Visible;
            ExportProgressBar.Value = 0;
            ProgressText.Text = "Preparando exportación…";
            SetStatus("Exportando…", StatusKind.Busy);

            var req = new ExportRequest(inputPath, outputPath, start, duration, opt.Kind, vol, hasAudio, srcWidth, srcHeight);

            string engineLabel = opt.Kind == ExportFormatKind.Mp4Precise ? "CPU · libx264" : "";
            var engineStatus = new Progress<string>(label =>
            {
                engineLabel = label;
                ProgressText.Text = label.StartsWith("GPU", StringComparison.Ordinal)
                    ? $"Exportando con {label}…"
                    : "Exportando en CPU (libx264)…";
            });
            var progress = new Progress<double>(p =>
            {
                ExportProgressBar.Value = p * 100;
                string suffix = string.IsNullOrEmpty(engineLabel) ? "" : $" · {engineLabel}";
                ProgressText.Text = $"Exportando video… {(int)Math.Round(p * 100)}%{suffix}";
            });

            var options = new ExportOptions
            {
                UseHardwareEncoding = true,
                EngineStatus = engineStatus
            };

            var result = await FFmpegService.ExportAsync(req, progress, _exportCts.Token, options);

            _lastExportedFile = outputPath;
            long size = new FileInfo(outputPath).Length;
            ExportProgressBar.Value = 100;
            string engineSummary = string.IsNullOrEmpty(engineLabel)
                ? ""
                : $" · {engineLabel}";
            ProgressText.Text = $"Listo · {TimeFormatter.FormatBytes(size)} · {result.Elapsed.TotalSeconds:0.0} s{engineSummary}";
            SuccessText.Text = "Guardado en:\n" + outputPath +
                               (result.UsedFallback ? "\n(Se usó CPU automáticamente al no responder la GPU)." : "");
            SuccessPanel.Visibility = Visibility.Visible;
            SetStatus("Exportado", StatusKind.Success);
        }
        catch (OperationCanceledException)
        {
            ProgressText.Text = "Exportación cancelada.";
            SetStatus("Listo", StatusKind.Normal);
        }
        catch (Exception ex)
        {
            ProgressText.Text = "No se pudo completar la exportación.";
            ShowError(ex.Message);
            SetStatus("Error al exportar", StatusKind.Error);
        }
        finally
        {
            _isExporting = false;
            _exportCts?.Dispose();
            _exportCts = null;
            ExportButton.Content = "Exportar recorte";
            SetMediaControlsEnabled(_mediaInfo is not null);
            OpenTopButton.IsEnabled = true;
            OpenEmptyButton.IsEnabled = true;
        }
    }

    private void OpenFolderButton_Click(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrEmpty(_lastExportedFile) || !File.Exists(_lastExportedFile)) return;
        try
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = "explorer.exe",
                Arguments = "/select,\"" + _lastExportedFile + "\"",
                UseShellExecute = true
            });
        }
        catch { }
    }

    #endregion

    #region Status & Errors

    private void SetStatus(string text, StatusKind kind)
    {
        StatusText.Text = text;
        switch (kind)
        {
            case StatusKind.Busy:
                StatusDot.Fill = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#E8482A"));
                StatusText.Foreground = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#C93A1F"));
                StatusPill.Background = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#FDECE8"));
                StatusPill.BorderBrush = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#F5C4B8"));
                break;
            case StatusKind.Error:
                StatusDot.Fill = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#D92D20"));
                StatusText.Foreground = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#B42318"));
                StatusPill.Background = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#FEF3F2"));
                StatusPill.BorderBrush = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#F7C5BF"));
                break;
            default:
                StatusDot.Fill = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#35B26F"));
                StatusText.Foreground = (Brush)FindResource("InkSoftBrush");
                StatusPill.Background = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#BFFFFFFF"));
                StatusPill.BorderBrush = (Brush)FindResource("LineBrush");
                break;
        }
    }

    private void ShowError(string message)
    {
        ErrorText.Text = message;
        ErrorPanel.Visibility = Visibility.Visible;
    }

    private void ClearError()
    {
        ErrorText.Text = "";
        ErrorPanel.Visibility = Visibility.Collapsed;
    }

    #endregion

    #region Keyboard & DragDrop

    private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (Keyboard.Modifiers.HasFlag(ModifierKeys.Control) && e.Key == Key.O)
        {
            e.Handled = true;
            if (!_isExporting) OpenButton_Click(this, new RoutedEventArgs());
            return;
        }

        if (_isExporting)
        {
            if (e.Key == Key.Escape) _exportCts?.Cancel();
            return;
        }

        if (_mediaInfo is null) return;

        if (Keyboard.FocusedElement is ComboBox or ComboBoxItem)
        {
            return;
        }

        switch (e.Key)
        {
            case Key.Space:
                e.Handled = true;
                TogglePlay();
                break;
            case Key.I when !Keyboard.Modifiers.HasFlag(ModifierKeys.Alt):
                e.Handled = true;
                MarkIn();
                break;
            case Key.O when !Keyboard.Modifiers.HasFlag(ModifierKeys.Alt):
                e.Handled = true;
                MarkOut();
                break;
            case Key.Left:
                e.Handled = true;
                SeekTo(_lastUiPosition - 0.5);
                break;
            case Key.Right:
                e.Handled = true;
                SeekTo(_lastUiPosition + 0.5);
                break;
        }
    }

    private void Window_DragOver(object sender, DragEventArgs e)
    {
        e.Effects = e.Data.GetDataPresent(DataFormats.FileDrop) ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = true;
    }

    private async void Window_Drop(object sender, DragEventArgs e)
    {
        if (_isExporting) return;
        if (e.Data.GetData(DataFormats.FileDrop) is string[] files && files.Length > 0)
        {
            await LoadFileAsync(files[0]);
        }
    }

    #endregion
}
