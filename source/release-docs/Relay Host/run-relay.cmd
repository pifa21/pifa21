@echo off
setlocal
cd /d "%~dp0"

where py >nul 2>&1
if errorlevel 1 (
  echo Python 3 Launcher ^(py.exe^) was not found. Install Python 3.10 or newer and try again.
  pause
  exit /b 1
)

if not exist "relay-token.txt" (
  echo Creating a private relay token...
  py -3 anti_revival_relay.py new-token --out relay-token.txt
  if errorlevel 1 (
    echo Token creation failed.
    pause
    exit /b 1
  )
  echo Copy the contents of relay-token.txt into the FIFA 20 launcher's Host - Relay settings.
)

echo Starting Anti Revival relay. Keep this window open; press Ctrl+C to stop.
py -3 anti_revival_relay.py serve --token-file relay-token.txt --bind 0.0.0.0
if errorlevel 1 (
  echo Relay stopped with an error. Check the firewall and port requirements in README.md.
  pause
  exit /b 1
)
