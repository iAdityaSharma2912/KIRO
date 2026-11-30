@echo off
setlocal
set "nivoraPort=%~1"
if not defined nivoraPort set "nivoraPort=8765"
set "nivoraAgent=%~dp0artifacts\windows\NivoraAgent.exe"
if not exist "%nivoraAgent%" set "nivoraAgent=%LOCALAPPDATA%\Nivora\app\NivoraAgent.exe"
if not exist "%nivoraAgent%" (
    echo Build Nivora first by running .\setup.ps1 from PowerShell in this folder.
    if /i not "%~2"=="--background" pause
    exit /b 1
)
start "Nivora agent" /min "%nivoraAgent%" --port "%nivoraPort%"
if /i "%~2"=="--background" exit /b 0
for /l %%i in (1,1,15) do (
    curl.exe --silent --fail --max-time 1 "http://127.0.0.1:%nivoraPort%/" | findstr /l /c:"<title>Nivora Dashboard</title>" >nul && goto dashboard
    timeout /t 1 /nobreak >nul
)
echo Nivora did not respond on port %nivoraPort%.
echo If another agent is using that port, try Start-Nivora.cmd 18765.
pause
exit /b 1

:dashboard
start "" "http://127.0.0.1:%nivoraPort%/"
