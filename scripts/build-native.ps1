param(
    [switch]$Zip
)

$ErrorActionPreference = "Stop"
$root = Split-Path -Parent $PSScriptRoot
Set-Location $root

Write-Host "=== Recorta - Build nativo para Windows ===" -ForegroundColor Cyan

# 1. Asegurar FFmpeg nativo (ffmpeg.exe + ffprobe.exe)
& powershell -NoProfile -ExecutionPolicy Bypass -File (Join-Path $root "scripts\setup-native.ps1")
if ($LASTEXITCODE -ne 0) { throw "No se pudo preparar FFmpeg nativo." }

# 2. Publicar aplicación self-contained para Windows x64
$publishDir = Join-Path $root "dist\Recorta"
if (Test-Path $publishDir) {
    Remove-Item -Recurse -Force $publishDir
}

Write-Host "Compilando Recorta.exe (Release, win-x64, self-contained)..." -ForegroundColor Cyan
dotnet publish (Join-Path $root "src\Recorta\Recorta.csproj") `
    -c Release `
    -r win-x64 `
    --self-contained true `
    -p:PublishSingleFile=false `
    -o $publishDir

if ($LASTEXITCODE -ne 0) { throw "dotnet publish falló con código $LASTEXITCODE." }

$exe = Join-Path $publishDir "Recorta.exe"
$bundledFfmpeg = Join-Path $publishDir "ffmpeg\ffmpeg.exe"
$libvlc = Join-Path $publishDir "libvlc\win-x64\libvlc.dll"

foreach ($required in @($exe, $bundledFfmpeg, $libvlc)) {
    if (-not (Test-Path $required)) {
        throw "Falta un archivo obligatorio en la publicación: $required"
    }
}

Write-Host "Paquete listo en: $publishDir" -ForegroundColor Green
Write-Host "Ejecutable: $exe" -ForegroundColor Green

if ($Zip) {
    $zipPath = Join-Path $root "dist\Recorta-win-x64.zip"
    if (Test-Path $zipPath) { Remove-Item $zipPath -Force }
    Write-Host "Creando archivo ZIP portable ($zipPath)..." -ForegroundColor Cyan
    Add-Type -AssemblyName System.IO.Compression.FileSystem
    $sw = [System.Diagnostics.Stopwatch]::StartNew()
    [System.IO.Compression.ZipFile]::CreateFromDirectory(
        $publishDir, $zipPath, [System.IO.Compression.CompressionLevel]::Fastest, $true)
    $sizeMb = [math]::Round((Get-Item $zipPath).Length / 1MB, 1)
    Write-Host "ZIP creado: $zipPath ($sizeMb MB en $($sw.Elapsed.TotalSeconds.ToString('0.0')) s)" -ForegroundColor Green
}
