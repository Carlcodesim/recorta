namespace Recorta.Models;

public sealed record MediaInfo(
    string FilePath,
    double DurationSeconds,
    int Width,
    int Height,
    string VideoCodec,
    string? AudioCodec,
    long SizeBytes,
    double Fps)
{
    public bool HasAudio => !string.IsNullOrWhiteSpace(AudioCodec);
    public string FormattedSize => TimeFormatter.FormatBytes(SizeBytes);
}
