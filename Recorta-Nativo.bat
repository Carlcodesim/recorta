@echo off
setlocal
cd /d "%~dp0"

set "EXE=%~dp0dist\Recorta\Recorta.exe"

if not exist "%EXE%" (
  echo Compilando Recorta nativo por primera vez...
  powershell -NoProfile -ExecutionPolicy Bypass -File "%~dp0scripts\build-native.ps1"
  if errorlevel 1 (
    echo.
    echo No se pudo compilar. Verifica que .NET SDK 10 este instalado.
    pause
    exit /b 1
  )
)

start "" "%EXE%"
endlocal
