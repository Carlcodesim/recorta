using System.Globalization;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using Recorta.Models;

namespace Recorta.Controls;

public sealed class TimelineControl : Control
{
    private const double GutterW = 34;
    private const double RulerH = 26;
    private const double VideoTop = 30;
    private const double VideoH = 60;
    private const double AudioTop = 96;
    private const double AudioH = 44;
    private const double BottomY = AudioTop + AudioH;

    private enum DragMode { None, In, Out, Playhead }

    private DragMode _dragMode = DragMode.None;
    private double _lastScrubTime;
    private DateTime _lastScrubSeek = DateTime.MinValue;

    static TimelineControl()
    {
        DefaultStyleKeyProperty.OverrideMetadata(typeof(TimelineControl),
            new FrameworkPropertyMetadata(typeof(Control)));
    }

    public TimelineControl()
    {
        Focusable = true;
        Background = Brushes.Transparent;
        ClipToBounds = false;
        Height = 148;
        SnapsToDevicePixels = true;
        IsEnabledChanged += (_, _) =>
        {
            if (!IsEnabled && _dragMode != DragMode.None)
            {
                _dragMode = DragMode.None;
                ReleaseMouseCapture();
                InvalidateVisual();
            }
        };
    }

    #region Dependency Properties

    public static readonly DependencyProperty DurationProperty =
        DependencyProperty.Register(nameof(Duration), typeof(double), typeof(TimelineControl),
            new FrameworkPropertyMetadata(0.0, FrameworkPropertyMetadataOptions.AffectsRender));

    public double Duration
    {
        get => (double)GetValue(DurationProperty);
        set => SetValue(DurationProperty, value);
    }

    public static readonly DependencyProperty TrimInProperty =
        DependencyProperty.Register(nameof(TrimIn), typeof(double), typeof(TimelineControl),
            new FrameworkPropertyMetadata(0.0, FrameworkPropertyMetadataOptions.AffectsRender));

    public double TrimIn
    {
        get => (double)GetValue(TrimInProperty);
        set => SetValue(TrimInProperty, value);
    }

    public static readonly DependencyProperty TrimOutProperty =
        DependencyProperty.Register(nameof(TrimOut), typeof(double), typeof(TimelineControl),
            new FrameworkPropertyMetadata(0.0, FrameworkPropertyMetadataOptions.AffectsRender));

    public double TrimOut
    {
        get => (double)GetValue(TrimOutProperty);
        set => SetValue(TrimOutProperty, value);
    }

    public static readonly DependencyProperty CurrentTimeProperty =
        DependencyProperty.Register(nameof(CurrentTime), typeof(double), typeof(TimelineControl),
            new FrameworkPropertyMetadata(0.0, FrameworkPropertyMetadataOptions.AffectsRender));

    public double CurrentTime
    {
        get => (double)GetValue(CurrentTimeProperty);
        set => SetValue(CurrentTimeProperty, value);
    }

    public static readonly DependencyProperty HasAudioProperty =
        DependencyProperty.Register(nameof(HasAudio), typeof(bool), typeof(TimelineControl),
            new FrameworkPropertyMetadata(true, FrameworkPropertyMetadataOptions.AffectsRender));

    public bool HasAudio
    {
        get => (bool)GetValue(HasAudioProperty);
        set => SetValue(HasAudioProperty, value);
    }

    #endregion

    public IList<ImageSource>? Thumbnails
    {
        get => _thumbnails;
        set { _thumbnails = value; UpdateAutomationStatus(); InvalidateVisual(); }
    }
    private IList<ImageSource>? _thumbnails;

    public float[]? Peaks
    {
        get => _peaks;
        set { _peaks = value; UpdateAutomationStatus(); InvalidateVisual(); }
    }
    private float[]? _peaks;

    protected override AutomationPeer OnCreateAutomationPeer()
        => new FrameworkElementAutomationPeer(this);

    private void UpdateAutomationStatus()
    {
        int thumbs = _thumbnails?.Count ?? 0;
        string audio = _peaks is { Length: > 0 } ? $"onda ({_peaks.Length} picos)" : (HasAudio ? "audio pendiente" : "sin audio");
        AutomationProperties.SetItemStatus(this, $"Miniaturas: {thumbs}; {audio}");
    }

    public string PlaceholderText
    {
        get => _placeholderText;
        set { _placeholderText = value; InvalidateVisual(); }
    }
    private string _placeholderText = "Carga un video para ver sus fotogramas y audio";

    public string AudioMessage
    {
        get => _audioMessage;
        set { _audioMessage = value; InvalidateVisual(); }
    }
    private string _audioMessage = "";

    public bool IsScrubbing => _dragMode != DragMode.None;

    public string? ActiveDragMode => _dragMode switch
    {
        DragMode.In => "in",
        DragMode.Out => "out",
        DragMode.Playhead => "playhead",
        _ => null
    };

    public event Action<double>? SeekRequested;
    public event Action<double, double>? TrimChanging;
    public event Action<double, double>? TrimCommitted;

    #region Brushes, Pens and Text

    private static SolidColorBrush FrozenBrush(string hex)
    {
        var b = new SolidColorBrush((Color)ColorConverter.ConvertFromString(hex));
        b.Freeze();
        return b;
    }

    private static Pen FrozenPen(Brush b, double thickness)
    {
        var p = new Pen(b, thickness);
        p.Freeze();
        return p;
    }

    private static readonly SolidColorBrush InkBrush = FrozenBrush("#17181C");
    private static readonly SolidColorBrush MutedBrush = FrozenBrush("#8C8E95");
    private static readonly SolidColorBrush LineBrush = FrozenBrush("#E6E4DF");
    private static readonly SolidColorBrush LineStrongBrush = FrozenBrush("#D8D5CE");
    private static readonly SolidColorBrush GridBrush = FrozenBrush("#F5F4F0");
    private static readonly SolidColorBrush AccentBrush = FrozenBrush("#E8482A");
    private static readonly SolidColorBrush AccentDarkBrush = FrozenBrush("#D63D20");
    private static readonly SolidColorBrush WaveSelectedBrush = FrozenBrush("#C7E8482A");
    private static readonly SolidColorBrush WaveDimBrush = FrozenBrush("#CFCDC5");
    private static readonly SolidColorBrush DimVideoBrush = FrozenBrush("#CCF5F4F0");
    private static readonly SolidColorBrush DimAudioBrush = FrozenBrush("#55F5F4F0");
    private static readonly SolidColorBrush DarkTrackBrush = FrozenBrush("#1E1F23");
    private static readonly SolidColorBrush AudioBgBrush = FrozenBrush("#F3F2EE");
    private static readonly SolidColorBrush GutterBgBrush = FrozenBrush("#FAFAF8");
    private static readonly SolidColorBrush PlaceholderBrush = FrozenBrush("#A6A9B1");
    private static readonly SolidColorBrush WhiteGripBrush = FrozenBrush("#D9FFFFFF");
    private static readonly SolidColorBrush CoralGuideBrush = FrozenBrush("#44E8482A");

    private static readonly Pen LinePen = FrozenPen(LineBrush, 1);
    private static readonly Pen LineStrongPen = FrozenPen(LineStrongBrush, 1);
    private static readonly Pen GridPen = FrozenPen(GridBrush, 1);
    private static readonly Pen AccentPen = FrozenPen(AccentBrush, 2);
    private static readonly Pen PlayheadPen = FrozenPen(InkBrush, 2);
    private static readonly Pen AudioBorderPen = FrozenPen(LineBrush, 1);
    private static readonly Pen CoralGuidePen = FrozenPen(CoralGuideBrush, 1);

    private static readonly Typeface MonoType = new("Consolas");
    private static readonly Typeface UiType = new(new FontFamily("Segoe UI"), FontStyles.Normal, FontWeights.SemiBold, FontStretches.Normal);
    private static readonly Typeface LabelType = new(new FontFamily("Segoe UI"), FontStyles.Normal, FontWeights.Medium, FontStretches.Normal);

    private static FormattedText MakeText(string text, double size, Brush brush, Typeface typeface, double pixelsPerDip)
    {
        return new FormattedText(text, CultureInfo.CurrentCulture, FlowDirection.LeftToRight,
            typeface, size, brush, pixelsPerDip);
    }

    #endregion

    protected override Size MeasureOverride(Size constraint)
    {
        double width = double.IsInfinity(constraint.Width) ? 800 : constraint.Width;
        return new Size(width, 148);
    }

    protected override void OnRender(DrawingContext dc)
    {
        base.OnRender(dc);

        double w = ActualWidth;
        if (w <= GutterW + 20) return;

        // Fondo transparente para recibir eventos de ratón en toda el área
        dc.DrawRectangle(Brushes.Transparent, null, new Rect(0, 0, w, ActualHeight));

        double trackX = GutterW;
        double trackW = Math.Max(10, w - GutterW - 2);
        double dpi = VisualTreeHelper.GetDpi(this).PixelsPerDip;

        // Regla de tiempos
        dc.DrawLine(LinePen, new Point(trackX, RulerH), new Point(trackX + trackW, RulerH));
        DrawGutterLabels(dc, dpi);

        double xIn = trackX, xOut = trackX + trackW;
        if (Duration > 0)
        {
            xIn = trackX + (TrimIn / Duration) * trackW;
            xOut = trackX + (TrimOut / Duration) * trackW;

            double step = TimeFormatter.ChooseRulerStep(Duration);
            int decimals = step < 1 ? 1 : 0;
            var labels = new List<(double X, string Text, bool First)>();

            for (double v = 0; v <= Duration + 1e-6; v += step)
            {
                double rounded = Math.Round(v, decimals);
                if (rounded > Duration) break;
                double tx = trackX + (rounded / Duration) * trackW;
                bool first = rounded == 0;
                dc.DrawLine(LineStrongPen, new Point(tx, RulerH - 6), new Point(tx, RulerH));

                // Líneas guía sutiles sobre las pistas
                dc.DrawLine(GridPen, new Point(tx, VideoTop + 1), new Point(tx, BottomY - 1));

                labels.Add((tx, TimeFormatter.FormatRulerLabel(rounded, step), first));
            }

            for (int i = 0; i < labels.Count; i++)
            {
                var (tx, text, _) = labels[i];
                var ft = MakeText(text, 9.5, MutedBrush, MonoType, dpi);
                double lx = tx - ft.Width / 2;
                if (i == 0) lx = trackX + 1;
                else if (i == labels.Count - 1) lx = Math.Min(trackX + trackW - ft.Width, tx - ft.Width / 2);
                lx = Math.Clamp(lx, trackX, Math.Max(trackX, trackX + trackW - ft.Width));
                dc.DrawText(ft, new Point(lx, RulerH - 20));
            }
        }

        // Pista V1 (video)
        var videoRect = new Rect(trackX, VideoTop, trackW, VideoH);
        dc.DrawRoundedRectangle(DarkTrackBrush, null, videoRect, 7, 7);

        dc.PushClip(new RectangleGeometry(videoRect, 7, 7));
        if (Duration > 0 && Thumbnails is { Count: > 0 })
        {
            int n = Thumbnails.Count;
            double slotW = trackW / n;
            double imgH = VideoH - 6;
            double imgW = imgH * (16.0 / 9.0);
            for (int i = 0; i < n; i++)
            {
                var slotRect = new Rect(trackX + i * slotW, VideoTop, slotW, VideoH);
                dc.PushClip(new RectangleGeometry(slotRect));
                double centerX = slotRect.Left + slotRect.Width / 2;
                dc.DrawImage(Thumbnails[i], new Rect(centerX - imgW / 2, VideoTop + 3, imgW, imgH));
                dc.Pop();
            }
        }
        else
        {
            string msg = Duration > 0 ? "Generando miniaturas…" : PlaceholderText;
            var ft = MakeText(msg, 12, PlaceholderBrush, LabelType, dpi);
            dc.DrawText(ft, new Point(trackX + (trackW - ft.Width) / 2, VideoTop + (VideoH - ft.Height) / 2));
        }
        dc.Pop();

        // Pista A1 (audio)
        var audioRect = new Rect(trackX, AudioTop, trackW, AudioH);
        dc.DrawRoundedRectangle(AudioBgBrush, AudioBorderPen, audioRect, 7, 7);

        dc.PushClip(new RectangleGeometry(audioRect, 7, 7));
        double midY = AudioTop + AudioH / 2;
        if (Peaks is { Length: > 0 })
        {
            const double slotPx = 3.0;
            const double barW = 2.0;
            int count = Math.Max(1, (int)(trackW / slotPx));
            for (int i = 0; i < count; i++)
            {
                double bx = trackX + i * slotPx + (slotPx - barW) / 2;
                int startP = (int)(i * (long)Peaks.Length / count);
                int endP = Math.Max(startP + 1, (int)((i + 1) * (long)Peaks.Length / count));
                endP = Math.Min(endP, Peaks.Length);
                float amp = 0;
                for (int k = startP; k < endP; k++) if (Peaks[k] > amp) amp = Peaks[k];
                amp = Math.Clamp(Math.Max(amp, 0.035f), 0f, 1f);

                double barH = Math.Max(2, amp * (AudioH - 8));
                double tAtBar = ((bx - trackX) / trackW) * Duration;
                bool inside = Duration > 0 && tAtBar >= TrimIn && tAtBar <= TrimOut;
                dc.DrawRectangle(inside ? WaveSelectedBrush : WaveDimBrush, null,
                    new Rect(bx, midY - barH / 2, barW, barH));
            }
        }
        else
        {
            string audioText = !string.IsNullOrEmpty(AudioMessage)
                ? AudioMessage
                : (Duration > 0 ? "Analizando audio…" : "");
            if (!string.IsNullOrEmpty(audioText))
            {
                var ft = MakeText(audioText, 10.5, MutedBrush, LabelType, dpi);
                dc.DrawText(ft, new Point(trackX + (trackW - ft.Width) / 2, midY - ft.Height / 2));
            }
        }
        dc.Pop();

        // Máscaras de zonas fuera del recorte + guías de selección
        if (Duration > 0)
        {
            if (xIn > trackX)
            {
                dc.DrawRectangle(DimVideoBrush, null, new Rect(trackX, VideoTop, xIn - trackX, VideoH));
                dc.DrawRectangle(DimAudioBrush, null, new Rect(trackX, AudioTop, xIn - trackX, AudioH));
            }
            if (xOut < trackX + trackW)
            {
                dc.DrawRectangle(DimVideoBrush, null, new Rect(xOut, VideoTop, trackX + trackW - xOut, VideoH));
                dc.DrawRectangle(DimAudioBrush, null, new Rect(xOut, AudioTop, trackX + trackW - xOut, AudioH));
            }

            // Marco coral en la pista de video y guías en audio
            dc.DrawLine(AccentPen, new Point(xIn, VideoTop + 1), new Point(xOut, VideoTop + 1));
            dc.DrawLine(AccentPen, new Point(xIn, VideoTop + VideoH - 1), new Point(xOut, VideoTop + VideoH - 1));
            dc.DrawLine(CoralGuidePen, new Point(xIn, VideoTop), new Point(xIn, BottomY));
            dc.DrawLine(CoralGuidePen, new Point(xOut, VideoTop), new Point(xOut, BottomY));
        }

        // Asas
        if (Duration > 0)
        {
            DrawHandle(dc, xIn, isLeft: true, active: _dragMode == DragMode.In);
            DrawHandle(dc, xOut, isLeft: false, active: _dragMode == DragMode.Out);
        }

        // Cabezal
        double px = trackX;
        if (Duration > 0) px = trackX + (Math.Clamp(CurrentTime, 0, Duration) / Duration) * trackW;
        dc.DrawLine(PlayheadPen, new Point(px, 2), new Point(px, BottomY));
        dc.DrawRoundedRectangle(InkBrush, null, new Rect(px - 7, 0, 14, 13), 3, 3);
        dc.DrawEllipse(AccentBrush, null, new Point(px, 6.5), 2, 2);
    }

    private void DrawGutterLabels(DrawingContext dc, double dpi)
    {
        DrawGutterBox(dc, "V1", VideoTop, VideoH, GutterBgBrush, dpi);
        DrawGutterBox(dc, "A1", AudioTop, AudioH, AudioBgBrush, dpi);
    }

    private static void DrawGutterBox(DrawingContext dc, string text, double top, double h, Brush bg, double dpi)
    {
        var rect = new Rect(2, top, 26, h);
        dc.DrawRoundedRectangle(bg, LinePen, rect, 6, 6);
        var ft = MakeText(text, 10, MutedBrush, UiType, dpi);
        dc.DrawText(ft, new Point(rect.Left + (rect.Width - ft.Width) / 2, top + (h - ft.Height) / 2));
    }

    private void DrawHandle(DrawingContext dc, double cx, bool isLeft, bool active)
    {
        double top = VideoTop - 3;
        double bottom = BottomY + 1;
        double width = active ? 12 : 10;
        var rect = new Rect(cx - width / 2, top, width, bottom - top);
        dc.DrawRoundedRectangle(active ? AccentDarkBrush : AccentBrush, null, rect, 4, 4);

        double midY = (top + bottom) / 2;
        dc.DrawLine(FrozenGripPen(), new Point(cx - 1.8, midY - 9), new Point(cx - 1.8, midY + 9));
        dc.DrawLine(FrozenGripPen(), new Point(cx + 1.8, midY - 9), new Point(cx + 1.8, midY + 9));
    }

    private static Pen? _gripPen;
    private static Pen FrozenGripPen()
    {
        if (_gripPen is null)
        {
            var p = new Pen(WhiteGripBrush, 1.2);
            p.Freeze();
            _gripPen = p;
        }
        return _gripPen;
    }

    #region Mouse interaction

    private void ComputeHandlePositions(out double trackX, out double trackW, out double xIn, out double xOut)
    {
        trackX = GutterW;
        trackW = Math.Max(10, ActualWidth - GutterW - 2);
        xIn = Duration > 0 ? trackX + (TrimIn / Duration) * trackW : trackX;
        xOut = Duration > 0 ? trackX + (TrimOut / Duration) * trackW : trackX + trackW;
    }

    private const double HandleHitRadius = 12;

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        Focus();
        if (!IsEnabled || Duration <= 0) return;

        Point pos = e.GetPosition(this);
        ComputeHandlePositions(out double trackX, out double trackW, out double xIn, out double xOut);

        bool nearIn = Math.Abs(pos.X - xIn) <= HandleHitRadius;
        bool nearOut = Math.Abs(pos.X - xOut) <= HandleHitRadius;

        if (nearIn && nearOut)
        {
            _dragMode = Math.Abs(pos.X - xIn) <= Math.Abs(pos.X - xOut) ? DragMode.In : DragMode.Out;
        }
        else if (nearIn) _dragMode = DragMode.In;
        else if (nearOut) _dragMode = DragMode.Out;
        else _dragMode = DragMode.Playhead;

        CaptureMouse();
        if (_dragMode == DragMode.Playhead)
        {
            ApplyPlayhead(pos.X, force: true);
        }

        InvalidateVisual();
        e.Handled = true;
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);

        if (_dragMode != DragMode.None)
        {
            Point pos = e.GetPosition(this);
            if (_dragMode == DragMode.In)
            {
                double time = TimeAtX(pos.X);
                SetCurrentValue(TrimInProperty, Math.Clamp(Math.Min(time, TrimOut - TrimState.MinGap), 0, Duration));
                TrimChanging?.Invoke(TrimIn, TrimOut);
            }
            else if (_dragMode == DragMode.Out)
            {
                double time = TimeAtX(pos.X);
                SetCurrentValue(TrimOutProperty, Math.Clamp(Math.Max(time, TrimIn + TrimState.MinGap), TrimIn, Duration));
                TrimChanging?.Invoke(TrimIn, TrimOut);
            }
            else
            {
                ApplyPlayhead(pos.X, force: false);
            }

            Cursor = Cursors.SizeWE;
            if (_dragMode == DragMode.Playhead) Cursor = Cursors.Cross;
            return;
        }

        if (!IsEnabled || Duration <= 0)
        {
            Cursor = Cursors.Arrow;
            return;
        }

        ComputeHandlePositions(out _, out _, out double xIn, out double xOut);
        Point p = e.GetPosition(this);
        Cursor = (Math.Abs(p.X - xIn) <= HandleHitRadius || Math.Abs(p.X - xOut) <= HandleHitRadius) ? Cursors.SizeWE : Cursors.Cross;
    }

    private double TimeAtX(double x)
    {
        ComputeHandlePositions(out double trackX, out double trackW, out _, out _);
        double ratio = Math.Clamp((x - trackX) / trackW, 0, 1);
        return ratio * Duration;
    }

    private void ApplyPlayhead(double x, bool force)
    {
        double t = TimeAtX(x);
        _lastScrubTime = t;
        SetCurrentValue(CurrentTimeProperty, t);

        var now = DateTime.UtcNow;
        if (force || (now - _lastScrubSeek).TotalMilliseconds >= 45)
        {
            _lastScrubSeek = now;
            SeekRequested?.Invoke(t);
        }
    }

    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        if (_dragMode == DragMode.None) return;

        if (_dragMode == DragMode.Playhead)
        {
            SeekRequested?.Invoke(_lastScrubTime);
        }
        else
        {
            TrimCommitted?.Invoke(TrimIn, TrimOut);
        }

        _dragMode = DragMode.None;
        if (IsMouseCaptured) ReleaseMouseCapture();
        InvalidateVisual();
        e.Handled = true;
    }

    protected override void OnLostMouseCapture(MouseEventArgs e)
    {
        base.OnLostMouseCapture(e);
        if (_dragMode != DragMode.None)
        {
            var ended = _dragMode;
            _dragMode = DragMode.None;
            if (ended is DragMode.In or DragMode.Out)
            {
                TrimCommitted?.Invoke(TrimIn, TrimOut);
            }
            InvalidateVisual();
        }
    }

    #endregion
}
