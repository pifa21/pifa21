@echo off
rem Opens the published Anti Grind Launcher (build it with Publish-AntiRevival-Launcher.ps1).
setlocal
set "LAUNCHER=%~dp0SEND TO PLAYERS\Anti Grind Launcher.exe"
if not exist "%LAUNCHER%" (
    echo Anti Grind Launcher is not published yet.
    echo Run: pwsh -NoProfile -ExecutionPolicy Bypass -File "%~dp0Publish-AntiRevival-Launcher.ps1" -ReplaceExisting
    pause
    exit /b 1
)
start "" "%LAUNCHER%"
exit /b 0