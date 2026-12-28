using System.Globalization;

namespace Recorta.Models;

public static class TimeFormatter
{
    public static string Format(double seconds)
    {
        if (!double.IsFinite(seconds) || seconds < 0) seconds = 0;
        int mins = (int)Math.Floor(seconds / 60);
        int secs = (int)Math.Floor(seconds % 60);
        int tenths = (int)Math.Floor((seconds % 1) * 10 + 1e-6);
        if (tenths > 9) tenths = 9;
        return string.Create(CultureInfo.InvariantCulture, $"{mins:D2}:{secs:D2}.{tenths}");
    }

    public static string FormatRulerLabel(double t, double step)
    {
        if (t < 0) t = 0;
        if (step < 1)
        {
            return t.ToString("0.0", CultureInfo.InvariantCulture) + "s";
        }

        int mins = (int)Math.Floor(t / 60);
        int secs = (int)Math.Round(t % 60);
        if (secs == 60)
        {
            mins += 1;
            secs = 0;
        }
        return string.Create(CultureInfo.InvariantCulture, $"{mins}:{secs:D2}");
    }

    public static double ChooseRulerStep(double duration)
    {
        double[] steps = { 0.2, 0.5, 1, 2, 5, 10, 15, 30, 60, 120, 300, 600, 1800 };
        foreach (double s in steps)
        {
            if (duration / s <= 14) return s;
        }
        return 3600;
    }

    public static string FormatBytes(long bytes)
    {
        if (bytes <= 0) return "—";
        string[] units = { "B", "KB", "MB", "GB" };
        int i = 0;
        double size = bytes;
        while (size >= 1024 && i < units.Length - 1)
        {
            size /= 1024;
            i++;
        }
        return string.Create(CultureInfo.InvariantCulture, $"{size.ToString(size >= 100 || i == 0 ? "0" : "0.0", CultureInfo.InvariantCulture)} {units[i]}");
    }
}
