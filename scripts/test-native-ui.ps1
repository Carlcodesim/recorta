<#
.SYNOPSIS
    Prueba E2E de interfaz nativa de Recorta (UI Automation + raton fisico + FFmpeg).

.DESCRIPTION
    Lanza dist\Recorta\Recorta.exe (o -ExePath), carga un clip de 12 s (generado con
    FFmpeg si no se pasa -InputMp4), comprueba reproduccion LibVLC, arrastre de asas,
    atajos, el dialogo nativo Guardar y la duracion del MP4 exportado.

    IMPORTANTE: mueve el cursor y el foco del escritorio. No uses el raton mientras corre.
    Ejecutar con Windows PowerShell en STA:
      powershell -NoProfile -Sta -ExecutionPolicy Bypass -File scripts\test-native-ui.ps1
#>
param(
    [string]$ExePath = "",
    [string]$InputMp4 = ""
)

$ErrorActionPreference = "Stop"

if ([Threading.Thread]::CurrentThread.ApartmentState -ne "STA") {
    throw "Este script necesita STA. Usa: powershell -NoProfile -Sta -ExecutionPolicy Bypass -File scripts\test-native-ui.ps1"
}

$rootDir = Split-Path -Parent $PSScriptRoot
if ([string]::IsNullOrWhiteSpace($ExePath)) {
    $ExePath = Join-Path $rootDir "dist\Recorta\Recorta.exe"
}
if (-not (Test-Path $ExePath)) {
    throw "No existe $ExePath. Compila antes con scripts\build-native.ps1 (o Recorta-Nativo.bat)."
}
$exeDir = Split-Path -Parent (Resolve-Path $ExePath).Path
$ffprobe = Join-Path $exeDir "ffmpeg\ffprobe.exe"
if (-not (Test-Path $ffprobe)) { $ffprobe = Join-Path $rootDir "tools\ffmpeg\ffprobe.exe" }
$ffmpeg = Join-Path $exeDir "ffmpeg\ffmpeg.exe"
if (-not (Test-Path $ffmpeg)) { $ffmpeg = Join-Path $rootDir "tools\ffmpeg\ffmpeg.exe" }

$workDir = Join-Path $env:TEMP ("recorta-ui-e2e-" + (Get-Date -Format "yyyyMMddHHmmss"))
New-Item -ItemType Directory -Force -Path $workDir | Out-Null

if ([string]::IsNullOrWhiteSpace($InputMp4)) {
    $InputMp4 = Join-Path $workDir "clip prueba 12s.mp4"
    Write-Host "Generando clip de prueba de 12 s en $InputMp4 ..." -ForegroundColor Cyan
    & $ffmpeg -y -v error -f lavfi -i "testsrc=size=640x360:rate=30:duration=12" `
        -f lavfi -i "sine=frequency=440:sample_rate=44100:duration=12" `
        -af "volume=0.2+0.8*abs(sin(t*2)):eval=frame" `
        -c:v libx264 -pix_fmt yuv420p -c:a aac -shortest $InputMp4
    if ($LASTEXITCODE -ne 0) { throw "No se pudo generar el clip de prueba con FFmpeg." }
}

$probeInfo = & $ffprobe -v error -show_entries format=duration -of json $InputMp4 | ConvertFrom-Json
$totalDur = [double]::Parse($probeInfo.format.duration, [Globalization.CultureInfo]::InvariantCulture)
$expectedName = [System.IO.Path]::GetFileNameWithoutExtension($InputMp4)

Add-Type -AssemblyName UIAutomationClient
Add-Type -AssemblyName UIAutomationTypes
Add-Type -AssemblyName System.Windows.Forms

Add-Type @"
using System;
using System.Text;
using System.Runtime.InteropServices;

public static class Win32Input {
    [DllImport("user32.dll")] public static extern bool SetCursorPos(int x, int y);
    [DllImport("user32.dll")] public static extern bool GetCursorPos(out POINT pt);
    [DllImport("user32.dll")] public static extern void mouse_event(uint dwFlags, uint dx, uint dy, uint dwData, UIntPtr dwExtraInfo);
    [DllImport("user32.dll")] public static extern bool SetForegroundWindow(IntPtr hWnd);
    [DllImport("user32.dll")] public static extern bool BringWindowToTop(IntPtr hWnd);
    [DllImport("user32.dll")] public static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);
    [DllImport("user32.dll")] public static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] public static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);
    [DllImport("kernel32.dll")] public static extern uint GetCurrentThreadId();
    [DllImport("user32.dll")] public static extern bool AttachThreadInput(uint idAttach, uint idAttachTo, bool fAttach);
    [DllImport("user32.dll")] public static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int X, int Y, int cx, int cy, uint uFlags);
    [DllImport("user32.dll")] public static extern IntPtr WindowFromPoint(POINT pt);
    [DllImport("user32.dll")] public static extern IntPtr GetAncestor(IntPtr hwnd, uint gaFlags);
    [DllImport("user32.dll")] public static extern uint GetDpiForWindow(IntPtr hWnd);
    [DllImport("user32.dll")] public static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, IntPtr lParam);
    [DllImport("user32.dll")] public static extern bool IsWindowVisible(IntPtr hWnd);
    [DllImport("user32.dll")] public static extern int GetWindowText(IntPtr hWnd, StringBuilder lpString, int nMaxCount);
    [DllImport("user32.dll")] public static extern int GetClassName(IntPtr hWnd, StringBuilder lpClassName, int nMaxCount);
    [DllImport("user32.dll")] public static extern IntPtr SendMessage(IntPtr hWnd, uint Msg, IntPtr wParam, IntPtr lParam);
    [DllImport("user32.dll")] public static extern bool PostMessage(IntPtr hWnd, uint Msg, IntPtr wParam, IntPtr lParam);

    public delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

    public struct POINT { public int X; public int Y; }

    public const uint LEFTDOWN = 0x0002;
    public const uint LEFTUP = 0x0004;
}
"@

$script:failCount = 0
$script:passCount = 0
$script:allowedRootHandles = New-Object 'System.Collections.Generic.HashSet[long]'

function Pass([string]$msg) {
    $script:passCount++
    Write-Host "[OK] $msg" -ForegroundColor Green
}

function Fail([string]$msg) {
    $script:failCount++
    Write-Host "[FAIL] $msg" -ForegroundColor Red
}

function Assert([bool]$cond, [string]$msg) {
    if ($cond) { Pass $msg } else { Fail $msg }
}

function Bring-ToFront([IntPtr]$hwnd) {
    for ($t = 0; $t -lt 10; $t++) {
        [void][Win32Input]::ShowWindow($hwnd, 9) # SW_RESTORE
        $fg = [Win32Input]::GetForegroundWindow()
        $fgThread = [Win32Input]::GetWindowThreadProcessId($fg, [ref]([uint32]$null))
        $curThread = [Win32Input]::GetCurrentThreadId()
        [void][Win32Input]::AttachThreadInput($curThread, $fgThread, $true)
        [void][Win32Input]::BringWindowToTop($hwnd)
        [void][Win32Input]::SetForegroundWindow($hwnd)
        [void][Win32Input]::AttachThreadInput($curThread, $fgThread, $false)
        Start-Sleep -Milliseconds 200
        if ([Win32Input]::GetForegroundWindow() -eq $hwnd) { return }
    }
}

function Set-CursorChecked([double]$x, [double]$y) {
    $tx = [int][Math]::Round($x)
    $ty = [int][Math]::Round($y)
    for ($i = 0; $i -lt 15; $i++) {
        [void][Win32Input]::SetCursorPos($tx, $ty)
        Start-Sleep -Milliseconds 25
        $p = New-Object Win32Input+POINT
        [void][Win32Input]::GetCursorPos([ref]$p)
        if ([Math]::Abs($p.X - $tx) -le 2 -and [Math]::Abs($p.Y - $ty) -le 2) { return }
    }
    throw "El cursor externo movio el puntero; no se pudo fijar en ($tx, $ty). No muevas el raton durante el test."
}

function Assert-PointOwned([double]$x, [double]$y) {
    $p = New-Object Win32Input+POINT
    $p.X = [int]$x
    $p.Y = [int]$y
    $hAt = [Win32Input]::WindowFromPoint($p)
    $rootH = [Win32Input]::GetAncestor($hAt, 2) # GA_ROOT
    $key = [long]$rootH.ToInt64()
    if (-not $script:allowedRootHandles.Contains($key)) {
        throw "SEGURIDAD TEST: el punto ($([int]$x), $([int]$y)) pertenece a otra ventana (HWND raiz $key). Interaccion abortada."
    }
}

function FindById($root, [string]$id) {
    $cond = New-Object System.Windows.Automation.PropertyCondition([System.Windows.Automation.AutomationElement]::AutomationIdProperty, $id)
    return $root.FindFirst([System.Windows.Automation.TreeScope]::Descendants, $cond)
}

function Get-Text($root, [string]$id) {
    $el = FindById $root $id
    if ($null -eq $el) { return "<NOT FOUND: $id>" }
    return [string]$el.Current.Name
}

function Get-Rect($root, [string]$id) {
    $el = FindById $root $id
    if ($null -eq $el) { throw "Elemento '$id' no encontrado en UIA" }
    $r = $el.Current.BoundingRectangle
    if ($r.Width -le 0 -or $r.Height -le 0) { throw "Elemento '$id' tiene tamano cero ($r)" }
    return $r
}

function Invoke-Control($root, [string]$id) {
    $el = FindById $root $id
    if ($null -eq $el) { throw "Elemento '$id' no encontrado para Invoke" }
    $pat = $null
    if ($el.TryGetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern, [ref]$pat)) {
        $pat.Invoke()
    } else {
        Click-Center $el.Current.BoundingRectangle
    }
}

function Click-Point([double]$x, [double]$y) {
    Assert-PointOwned $x $y
    Set-CursorChecked $x $y
    Assert-PointOwned $x $y
    [Win32Input]::mouse_event([Win32Input]::LEFTDOWN, 0, 0, 0, [UIntPtr]::Zero)
    Start-Sleep -Milliseconds 60
    [Win32Input]::mouse_event([Win32Input]::LEFTUP, 0, 0, 0, [UIntPtr]::Zero)
    Start-Sleep -Milliseconds 120
}

function Click-Center($rect) {
    Click-Point ($rect.X + $rect.Width / 2) ($rect.Y + $rect.Height / 2)
}

function Drag-Mouse([double]$x1, [double]$y1, [double]$x2, [double]$y2) {
    Assert-PointOwned $x1 $y1
    Set-CursorChecked $x1 $y1
    Assert-PointOwned $x1 $y1
    [Win32Input]::mouse_event([Win32Input]::LEFTDOWN, 0, 0, 0, [UIntPtr]::Zero)
    Start-Sleep -Milliseconds 80
    $steps = 15
    for ($i = 1; $i -le $steps; $i++) {
        $px = [int]($x1 + ($x2 - $x1) * ($i / $steps))
        $py = [int]($y1 + ($y2 - $y1) * ($i / $steps))
        [void][Win32Input]::SetCursorPos($px, $py)
        Start-Sleep -Milliseconds 20
    }
    Set-CursorChecked $x2 $y2
    Start-Sleep -Milliseconds 80
    [Win32Input]::mouse_event([Win32Input]::LEFTUP, 0, 0, 0, [UIntPtr]::Zero)
    Start-Sleep -Milliseconds 350
}

function Parse-Time([string]$s) {
    $parts = $s.Split(":")
    if ($parts.Count -ne 2) { return -1 }
    return ([double]$parts[0]) * 60 + [double]::Parse($parts[1], [Globalization.CultureInfo]::InvariantCulture)
}

function Get-TopLevelHandlesForPid([int]$targetPid) {
    $handles = New-Object System.Collections.ArrayList
    $cb = [Win32Input+EnumWindowsProc]{
        param($hWnd, $lParam)
        [uint32]$wpid = 0
        [void][Win32Input]::GetWindowThreadProcessId($hWnd, [ref]$wpid)
        if ($wpid -eq $targetPid -and [Win32Input]::IsWindowVisible($hWnd)) {
            [void]$handles.Add($hWnd)
        }
        return $true
    }
    [void][Win32Input]::EnumWindows($cb, [IntPtr]::Zero)
    return $handles
}

$proc = $null
try {
    Write-Host "Lanzando $ExePath con video: $InputMp4" -ForegroundColor Cyan
    $proc = Start-Process -FilePath $ExePath -ArgumentList @("`"$InputMp4`"") -PassThru

    $hwnd = [IntPtr]::Zero
    for ($i = 0; $i -lt 50; $i++) {
        $proc.Refresh()
        if ($proc.HasExited) { throw "Recorta.exe se cerro inesperadamente al iniciar (ExitCode=$($proc.ExitCode))" }
        if ($proc.MainWindowHandle -ne [IntPtr]::Zero) { $hwnd = $proc.MainWindowHandle; break }
        Start-Sleep -Milliseconds 200
    }
    Assert ($hwnd -ne [IntPtr]::Zero) "Ventana principal de Recorta creada (HWND=$hwnd)"
    if ($hwnd -eq [IntPtr]::Zero) { throw "Sin ventana principal" }

    # Colocar en monitor primario (x=20, y=20 fisicos) para tener coordenadas inequivocas
    [void][Win32Input]::SetWindowPos($hwnd, [IntPtr]::Zero, 20, 20, 0, 0, 0x0001)
    [void]$script:allowedRootHandles.Add([long]$hwnd.ToInt64())
    Bring-ToFront $hwnd
    Start-Sleep -Milliseconds 1000

    Assert ([Win32Input]::GetForegroundWindow() -eq $hwnd) "Recorta es la ventana en primer plano (GetForegroundWindow coincide)"

    $root = [System.Windows.Automation.AutomationElement]::FromHandle($hwnd)
    Assert ($root.Current.Name -eq "Recorta") "Titulo de ventana es 'Recorta'"

    $dpi = [Win32Input]::GetDpiForWindow($hwnd)
    $scale = $dpi / 96.0
    Write-Host "DPI ventana: $dpi (escala $scale)"

    # Esperar a que el video termine de cargarse
    $loaded = $false
    for ($i = 0; $i -lt 80; $i++) {
        $st = Get-Text $root "StatusText"
        if ($st -eq "Listo") { $loaded = $true; break }
        if ($st -like "Error*") { break }
        Start-Sleep -Milliseconds 250
    }
    Assert $loaded "Estado de carga llego a 'Listo' (actual: '$(Get-Text $root "StatusText")')"

    $errEl = FindById $root "ErrorText"
    $errMsg = if ($errEl) { $errEl.Current.Name } else { "" }
    Assert ([string]::IsNullOrEmpty($errMsg)) "Sin mensaje de error visible tras cargar el video"

    Assert ((Get-Text $root "ProjectNameText") -eq $expectedName) "Nombre del proyecto: $(Get-Text $root "ProjectNameText")"
    $totalRounded = [Math]::Round($totalDur, 1)
    Assert ([Math]::Abs((Parse-Time (Get-Text $root "MetaDurationText")) - $totalRounded) -lt 0.05) "Duracion total detectada $(Get-Text $root "MetaDurationText")"

    # Esperar a que ItemStatus confirme miniaturas reales y picos de audio reales
    $itemStatus = ""
    for ($i = 0; $i -lt 80; $i++) {
        $tlEl = FindById $root "Timeline"
        if ($null -ne $tlEl) {
            $itemStatus = [string]$tlEl.Current.ItemStatus
            if ($itemStatus -match "Miniaturas: ([1-9]\d*); onda") { break }
        }
        Start-Sleep -Milliseconds 250
    }
    Assert ($itemStatus -match "Miniaturas: ([1-9]\d*); onda") "Timeline tiene miniaturas y onda reales cargadas ($itemStatus)"

    # Geometria dentro de la ventana
    $winRect = $root.Current.BoundingRectangle
    foreach ($id in @("OpenTopButton", "PlayButton", "SeekSlider", "InLabel", "OutLabel", "DurLabel", "VolumeSlider", "FormatComboBox", "ExportButton", "Timeline", "ResetTrimButton")) {
        try {
            $r = Get-Rect $root $id
            $inside = ($r.Left -ge $winRect.Left - 2 -and $r.Right -le $winRect.Right + 2 -and $r.Top -ge $winRect.Top - 2 -and $r.Bottom -le $winRect.Bottom + 2)
            Assert $inside "Control '$id' dentro de la ventana ($([int]$r.X),$([int]$r.Y) $([int]$r.Width)x$([int]$r.Height))"
        } catch {
            Fail $_.Exception.Message
        }
    }
    $fmtRect = Get-Rect $root "FormatComboBox"
    Assert ($fmtRect.Height -ge 34) "ComboBox de formato tiene altura adecuada ($($fmtRect.Height) px fisicos)"

    # Reproduccion LibVLC
    Invoke-Control $root "PlayButton"
    Start-Sleep -Milliseconds 1800
    $t1 = Parse-Time (Get-Text $root "TimeNowText")
    Invoke-Control $root "PlayButton"
    Start-Sleep -Milliseconds 400
    $t2 = Parse-Time (Get-Text $root "TimeNowText")
    Start-Sleep -Milliseconds 600
    $t3 = Parse-Time (Get-Text $root "TimeNowText")
    Write-Host "Tiempos reproduccion: tras 1.8s=$t1, pausa=$t2, +0.6s=$t3"
    Assert ($t1 -gt 0.4) "Reproduccion nativa LibVLC avanza ($t1 s)"
    Assert ([Math]::Abs($t3 - $t2) -lt 0.25) "Pausa detiene el avance ($t2 vs $t3)"

    Bring-ToFront $hwnd
    Assert ([Win32Input]::GetForegroundWindow() -eq $hwnd) "Ventana sigue en primer plano tras probar LibVLC"

    # Arrastrar asas con raton fisico
    $tlRect = Get-Rect $root "Timeline"
    $trackX = $tlRect.Left + 34 * $scale
    $trackW = $tlRect.Width - 36 * $scale
    $yTrack = $tlRect.Top + 60 * $scale

    $inTargetSec = [Math]::Round($totalDur * (2.5 / 12.0), 1)
    $outTargetSec = [Math]::Round($totalDur * 0.75, 1)
    $targetInX = $trackX + ($trackW * ($inTargetSec / $totalDur))
    Drag-Mouse $trackX $yTrack $targetInX $yTrack
    $inVal = Parse-Time (Get-Text $root "InLabel")
    $outVal = Parse-Time (Get-Text $root "OutLabel")
    Write-Host "Tras arrastrar asa In: InLabel=$inVal OutLabel=$outVal"
    Assert ([Math]::Abs($inVal - $inTargetSec) -lt 0.35) "Arrastre del asa de entrada ajusto TrimIn a ~$inTargetSec s ($inVal s)"
    Assert ([Math]::Abs($outVal - $totalDur) -lt 0.2) "TrimOut permanecio al final durante arrastre de entrada ($outVal)"

    $targetOutX = $trackX + ($trackW * ($outTargetSec / $totalDur))
    Drag-Mouse ($trackX + $trackW) $yTrack $targetOutX $yTrack
    $inVal = Parse-Time (Get-Text $root "InLabel")
    $outVal = Parse-Time (Get-Text $root "OutLabel")
    $durVal = Parse-Time (Get-Text $root "DurLabel")
    Write-Host "Tras arrastrar asa Out: InLabel=$inVal OutLabel=$outVal DurLabel=$durVal"
    Assert ([Math]::Abs($outVal - $outTargetSec) -lt 0.35) "Arrastre del asa de salida ajusto TrimOut a ~$outTargetSec s ($outVal s)"
    Assert ([Math]::Abs($durVal - ($outVal - $inVal)) -lt 0.25) "DurLabel coincide con Out-In ($durVal s)"

    Invoke-Control $root "ResetTrimButton"
    Start-Sleep -Milliseconds 400
    Assert ([Math]::Abs((Parse-Time (Get-Text $root "InLabel"))) -lt 0.05 -and [Math]::Abs((Parse-Time (Get-Text $root "OutLabel")) - $totalDur) -lt 0.2) "Boton 'Restablecer recorte' vuelve al clip completo"

    # Atajo de teclado I
    Click-Point ($trackX + $trackW * 0.25) $yTrack
    Start-Sleep -Milliseconds 400
    Bring-ToFront $hwnd
    $wshell = New-Object -ComObject WScript.Shell
    $wshell.SendKeys("i")
    Start-Sleep -Milliseconds 500
    $inAfterKey = Parse-Time (Get-Text $root "InLabel")
    Assert ([Math]::Abs($inAfterKey - ($totalDur * 0.25)) -lt 0.4) "Atajo de teclado 'I' marco entrada en cabezal ($inAfterKey s)"

    # Preparar recorte de ~1.0s a ~5.5s (escalado a la duracion) para exportar
    Invoke-Control $root "ResetTrimButton"
    Start-Sleep -Milliseconds 300
    $expInTarget = [Math]::Min(1.0, $totalDur * 0.08)
    $expOutTarget = [Math]::Min(5.5, $totalDur * 0.46)
    Drag-Mouse $trackX $yTrack ($trackX + $trackW * ($expInTarget / $totalDur)) $yTrack
    Drag-Mouse ($trackX + $trackW) $yTrack ($trackX + $trackW * ($expOutTarget / $totalDur)) $yTrack
    $expIn = Parse-Time (Get-Text $root "InLabel")
    $expOut = Parse-Time (Get-Text $root "OutLabel")
    $expDur = $expOut - $expIn
    Write-Host "Recorte a exportar desde UI: $expIn s -> $expOut s (duracion $expDur s)"

    Bring-ToFront $hwnd
    Click-Center (Get-Rect $root "ExportButton")

    # Buscar ventana de dialogo nativo #32770 del mismo PID
    $dlgHwnd = [IntPtr]::Zero
    $dlgTitle = ""
    for ($i = 0; $i -lt 40; $i++) {
        $tops = Get-TopLevelHandlesForPid $proc.Id
        foreach ($h in $tops) {
            if ($h -ne $hwnd) {
                $sbCls = New-Object System.Text.StringBuilder 256
                [void][Win32Input]::GetClassName($h, $sbCls, 256)
                if ($sbCls.ToString() -eq "#32770") {
                    $sbTxt = New-Object System.Text.StringBuilder 512
                    [void][Win32Input]::GetWindowText($h, $sbTxt, 512)
                    $dlgHwnd = $h
                    $dlgTitle = $sbTxt.ToString()
                    break
                }
            }
        }
        if ($dlgHwnd -ne [IntPtr]::Zero) { break }
        Start-Sleep -Milliseconds 200
    }
    Assert ($dlgHwnd -ne [IntPtr]::Zero) "Dialogo nativo Guardar se abrio (titulo: '$dlgTitle')"

    $uiOutFile = Join-Path $workDir "ui_export.mp4"
    if ($dlgHwnd -ne [IntPtr]::Zero) {
        [void]$script:allowedRootHandles.Add([long]$dlgHwnd.ToInt64())
        $dlgRoot = [System.Windows.Automation.AutomationElement]::FromHandle($dlgHwnd)
        Bring-ToFront $dlgHwnd

        $editCond = New-Object System.Windows.Automation.PropertyCondition([System.Windows.Automation.AutomationElement]::ClassNameProperty, "Edit")
        $edit = $dlgRoot.FindFirst([System.Windows.Automation.TreeScope]::Descendants, $editCond)
        Assert ($null -ne $edit) "Campo de nombre de archivo encontrado en el dialogo nativo"
        if ($null -ne $edit) {
            $er = $edit.Current.BoundingRectangle
            Click-Point ($er.Left + 60) ($er.Top + $er.Height / 2)
            Start-Sleep -Milliseconds 150
            [System.Windows.Forms.Clipboard]::SetText($uiOutFile)
            [System.Windows.Forms.SendKeys]::SendWait("^a")
            Start-Sleep -Milliseconds 120
            [System.Windows.Forms.SendKeys]::SendWait("^v")
            Start-Sleep -Milliseconds 400
            $editNow = $dlgRoot.FindFirst([System.Windows.Automation.TreeScope]::Descendants, $editCond)
            $typedVal = [string]$editNow.Current.Name
            Write-Host "Campo Nombre tras pegar: '$typedVal'"
            Assert ($typedVal -eq $uiOutFile) "El dialogo nativo acepto la ruta de salida personalizada"
        }

        # Enviar comando IDOK (Guardar) directamente al dialogo nativo
        [void][Win32Input]::SendMessage($dlgHwnd, 0x0111, [IntPtr]1, [IntPtr]::Zero)
        Start-Sleep -Milliseconds 800
    }

    $exported = $false
    for ($i = 0; $i -lt 150; $i++) {
        $st = Get-Text $root "StatusText"
        if ($st -eq "Exportado") { $exported = $true; break }
        if ($st -like "Error*") { break }
        Start-Sleep -Milliseconds 300
    }
    Assert $exported "Exportacion desde la UI completo con estado 'Exportado' (estado: '$(Get-Text $root "StatusText")')"
    if (-not $exported) {
        $et = FindById $root "ErrorText"
        if ($et) { Write-Host "ErrorText UI: $($et.Current.Name)" -ForegroundColor Yellow }
        Write-Host "ProgressText UI: $(Get-Text $root "ProgressText")" -ForegroundColor Yellow
    }
    Assert (Test-Path $uiOutFile) "Archivo exportado existe en la ruta elegida: $uiOutFile"

    if (Test-Path $uiOutFile) {
        $probeJson = & $ffprobe -v error -show_entries format=duration -of json $uiOutFile | ConvertFrom-Json
        $outDur = [double]::Parse($probeJson.format.duration, [Globalization.CultureInfo]::InvariantCulture)
        Write-Host "Duracion real del MP4 exportado por la UI: $outDur s (esperada ~$expDur s)"
        Assert ([Math]::Abs($outDur - $expDur) -lt 0.3) "Duracion del MP4 exportado desde la UI coincide con el recorte"

        $succ = Get-Text $root "SuccessText"
        Assert ($succ -like "*ui_export*") "Panel verde de exito muestra la ruta exportada"
    }

    [void]($proc.CloseMainWindow())
    $exited = $proc.WaitForExit(8000)
    Assert $exited "Recorta.exe cerro limpiamente (sin cuelgues de LibVLC/FFmpeg)"
    if ($exited) {
        Assert ($proc.ExitCode -eq 0) "ExitCode de cierre limpio = 0 (actual: $($proc.ExitCode))"
    }
}
finally {
    if ($null -ne $proc -and -not $proc.HasExited) {
        $tops = Get-TopLevelHandlesForPid $proc.Id
        foreach ($h in $tops) {
            [void][Win32Input]::PostMessage($h, 0x0010, [IntPtr]::Zero, [IntPtr]::Zero) # WM_CLOSE
        }
        Start-Sleep -Seconds 1
        if (-not $proc.HasExited) {
            Stop-Process -Id $proc.Id -Force -ErrorAction SilentlyContinue
        }
    }
}

Write-Host ""
Write-Host "RESUMEN UI E2E: $($script:passCount) OK, $($script:failCount) FALLOS" -ForegroundColor Cyan
if ($script:failCount -gt 0) { exit 1 } else { exit 0 }
