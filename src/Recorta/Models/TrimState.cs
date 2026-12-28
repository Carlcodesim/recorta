namespace Recorta.Models;

public sealed class TrimState
{
    public const double MinGap = 0.2;

    public double Duration { get; private set; }
    public double TrimIn { get; private set; }
    public double TrimOut { get; private set; }

    public double CutDuration => Math.Max(0, TrimOut - TrimIn);

    public event Action? Changed;

    public void Load(double duration)
    {
        Duration = Math.Max(0, duration);
        TrimIn = 0;
        TrimOut = Duration;
        Changed?.Invoke();
    }

    public void Clear()
    {
        Duration = 0;
        TrimIn = 0;
        TrimOut = 0;
        Changed?.Invoke();
    }

    public void Reset()
    {
        SetTrim(0, Duration);
    }

    public void SetTrim(double trimIn, double trimOut)
    {
        if (Duration <= 0) return;

        double maxIn = Math.Max(0, Duration - MinGap);
        double clampedIn = Math.Clamp(trimIn, 0, maxIn);
        double clampedOut = Math.Clamp(trimOut, clampedIn + MinGap, Duration);

        // Handle precision when clamping out first
        if (clampedOut - clampedIn < MinGap)
        {
            clampedIn = Math.Max(0, clampedOut - MinGap);
        }

        TrimIn = Math.Round(clampedIn, 3);
        TrimOut = Math.Round(clampedOut, 3);
        Changed?.Invoke();
    }

    public void SetInAt(double position)
    {
        if (Duration <= 0) return;
        SetTrim(Math.Clamp(position, 0, TrimOut - MinGap), TrimOut);
    }

    public void SetOutAt(double position)
    {
        if (Duration <= 0) return;
        SetTrim(TrimIn, Math.Clamp(position, TrimIn + MinGap, Duration));
    }
}
