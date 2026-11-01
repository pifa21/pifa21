@echo off
rem Opens the published Anti Revival Launcher (build it with Publish-AntiRevival-Launcher.ps1).
setlocal
set "LAUNCHER=%~dp0SEND TO PLAYERS\Anti Revival Launcher.exe"
if not exist "%LAUNCHER%" (
    echo Anti Revival Launcher is not published yet.
    echo Run: pwsh -NoProfile -ExecutionPolicy Bypass -File "%~dp0Publish-AntiRevival-Launcher.ps1" -ReplaceExisting
    pause
    exit /b 1
)
start "" "%LAUNCHER%"
exit /b 0