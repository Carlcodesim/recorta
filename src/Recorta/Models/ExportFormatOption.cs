namespace Recorta.Models;

public enum ExportFormatKind
{
    Mp4Precise,
    Mp4FastCopy,
    Webm
}

public sealed record ExportFormatOption(
    ExportFormatKind Kind,
    string DisplayName,
    string Extension,
    string DialogFilter,
    string Hint)
{
    public override string ToString() => DisplayName;

    public static readonly ExportFormatOption[] All =
    {
        new(
            ExportFormatKind.Mp4Precise,
            "MP4 · Preciso (H.264 + AAC)",
            "mp4",
            "Video MP4 (*.mp4)|*.mp4",
            "Recorte exacto al milisegundo y aplica el volumen elegido. Universal."),
        new(
            ExportFormatKind.Mp4FastCopy,
            "MP4 · Rápido (sin recodificar)",
            "mp4",
            "Video MP4 (*.mp4)|*.mp4",
            "Instantáneo. Corta en el fotograma clave más cercano y conserva el volumen original."),
        new(
            ExportFormatKind.Webm,
            "WebM · VP8 + Opus",
            "webm",
            "Video WebM (*.webm)|*.webm",
            "Formato abierto ideal para web. Re-codifica video y audio.")
    };
}

public sealed record ExportRequest(
    string InputPath,
    string OutputPath,
    double StartSeconds,
    double DurationSeconds,
    ExportFormatKind Format,
    double VolumePercent,
    bool HasAudio,
    int Width = 0,
    int Height = 0);
