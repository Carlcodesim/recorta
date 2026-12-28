@echo off
cd /d "%~dp0"

if not exist "vendor\core\ffmpeg-core.wasm" (
  echo Instalando dependencias por primera vez...
  call npm install
  if errorlevel 1 (
    echo No se pudieron instalar las dependencias. Verifica que Node.js este instalado.
    pause
    exit /b 1
  )
)

powershell -NoProfile -Command "try { $r = Invoke-WebRequest -Uri 'http://localhost:5173' -UseBasicParsing -TimeoutSec 1; exit 0 } catch { exit 1 }"
if %errorlevel%==0 (
  start "" "http://localhost:5173"
  exit /b 0
)
start "" cmd /c "timeout /t 1 /nobreak >nul & start http://localhost:5173"
node server.mjs
