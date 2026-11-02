@echo off
rem Opens both Anti Revival Admin Panels on the VPS through an encrypted SSH tunnel (the panels never face the internet).
rem Needs the owner's SSH key at %USERPROFILE%\.ssh\antirevival_vps. Sign in as kevin. Close this window to close the tunnel.
setlocal
set "KEY=%USERPROFILE%\.ssh\antirevival_vps"
if not exist "%KEY%" (
    echo The SSH key %KEY% was not found on this PC.
    pause
    exit /b 1
)
echo FIFA 21 Admin Panel: http://127.0.0.1:18448/panel/   (sign in as kevin)
echo FIFA 20 Admin Panel: http://127.0.0.1:18460/         (sign in as kevin)
echo Keep this window open while you use the panels; closing it closes the tunnel.
start "" /min cmd /c "timeout /t 4 /nobreak >nul & start http://127.0.0.1:18448/panel/ & start http://127.0.0.1:18460/"
ssh -i "%KEY%" -o ExitOnForwardFailure=yes -o ServerAliveInterval=30 -N -L 18448:127.0.0.1:18448 -L 18460:127.0.0.1:18460 azureuser@20.217.82.57
echo The tunnel closed.
pause
