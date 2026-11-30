@echo off
setlocal
set "kiroPort=%~1"
if not defined kiroPort set "kiroPort=8765"
set "kiroAgent=%~dp0artifacts\windows\KIROAgent.exe"
if not exist "%kiroAgent%" set "kiroAgent=%LOCALAPPDATA%\KIRO\app\KIROAgent.exe"
if not exist "%kiroAgent%" (
    echo Build KIRO first by running .\setup.ps1 from PowerShell in this folder.
    if "%~2"=="" pause
    exit /b 1
)
start "KIRO agent" /b "%kiroAgent%" --port "%kiroPort%"
if /i "%~2"=="--background" exit /b 0
for /l %%i in (1,1,15) do (
    curl.exe --silent --fail --max-time 1 "http://127.0.0.1:%kiroPort%/" | findstr /l /c:"<title>KIRO Dashboard</title>" >nul && goto dashboard
    timeout /t 1 /nobreak >nul
)
echo KIRO did not respond on port %kiroPort%.
echo If another agent is using that port, try Start-KIRO.cmd 18765.
if "%~2"=="" pause
exit /b 1

:dashboard
start "" "http://127.0.0.1:%kiroPort%/"
