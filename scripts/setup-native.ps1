param(
    [string]$Destination = ""
)

$ErrorActionPreference = "Stop"
$root = Split-Path -Parent $PSScriptRoot
if ([string]::IsNullOrWhiteSpace($Destination)) {
    $Destination = Join-Path $root "tools\ffmpeg"
}

$ffmpegExe = Join-Path $Destination "ffmpeg.exe"
$ffprobeExe = Join-Path $Destination "ffprobe.exe"

if ((Test-Path $ffmpegExe) -and (Test-Path $ffprobeExe)) {
    Write-Host "FFmpeg nativo ya esta disponible en $Destination" -ForegroundColor Green
    exit 0
}

New-Item -ItemType Directory -Force -Path $Destination | Out-Null
$tempDir = Join-Path $env:TEMP ("recorta-ffmpeg-" + [guid]::NewGuid().ToString("N"))
New-Item -ItemType Directory -Force -Path $tempDir | Out-Null

try {
    $zipPath = Join-Path $tempDir "ffmpeg.zip"
    $url = "https://github.com/GyanD/codexffmpeg/releases/download/9.1/ffmpeg-9.1-essentials_build.zip"
    Write-Host "Descargando FFmpeg nativo desde $url ..." -ForegroundColor Cyan

    $curl = Join-Path $env:SystemRoot "System32\curl.exe"
    if (Test-Path $curl) {
        & $curl -L --fail --retry 3 --connect-timeout 20 -o $zipPath $url
        if ($LASTEXITCODE -ne 0) { throw "La descarga fallo con codigo $LASTEXITCODE" }
    } else {
        $ProgressPreference = 'SilentlyContinue'
        Invoke-WebRequest -Uri $url -OutFile $zipPath -UseBasicParsing -TimeoutSec 900
        $ProgressPreference = 'Continue'
    }

    Write-Host "Extrayendo ffmpeg.exe y ffprobe.exe..." -ForegroundColor Cyan
    Add-Type -AssemblyName System.IO.Compression.FileSystem
    $zip = [System.IO.Compression.ZipFile]::OpenRead($zipPath)
    try {
        foreach ($entry in $zip.Entries) {
            if ($entry.FullName -match '/bin/(ffmpeg|ffprobe)\.exe$') {
                $target = Join-Path $Destination $entry.Name
                [System.IO.Compression.ZipFileExtensions]::ExtractToFile($entry, $target, $true)
            }
        }
    } finally {
        $zip.Dispose()
    }

    if (-not (Test-Path $ffmpegExe) -or -not (Test-Path $ffprobeExe)) {
        throw "No se encontraron ffmpeg.exe o ffprobe.exe dentro del ZIP descargado."
    }

    Write-Host "FFmpeg nativo listo en $Destination" -ForegroundColor Green
} finally {
    Remove-Item -Recurse -Force $tempDir -ErrorAction SilentlyContinue
}
