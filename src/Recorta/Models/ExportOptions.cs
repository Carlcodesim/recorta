namespace Recorta.Models;

public sealed record ExportOptions
{
    /// <summary>
    /// Intentar usar codificación por hardware (NVENC / Quick Sync / AMF) en MP4 preciso.
    /// Si el encoder de GPU falla durante la exportación, recurre automáticamente a libx264 (CPU).
    /// </summary>
    public bool UseHardwareEncoding { get; init; } = true;

    /// <summary>
    /// Forzar un encoder específico (por ejemplo "h264_nvenc", "h264_qsv", "h264_amf").
    /// Null = elegir automáticamente el mejor disponible. Útil para pruebas.
    /// </summary>
    public string? PreferredHardwareEncoderId { get; init; }

    /// <summary>
    /// Avisos de etapa/motor para mostrar en la interfaz (por ejemplo "GPU · Intel Quick Sync").
    /// </summary>
    public IProgress<string>? EngineStatus { get; init; }
}

public sealed record ExportResult(
    string VideoEncoder,
    bool UsedHardware,
    bool UsedFallback,
    TimeSpan Elapsed);
