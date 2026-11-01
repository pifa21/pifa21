@echo off
rem Repairs this PC's FIFA 21 host after the 3.0.40 / 3.1.x Icon change (see repair-icons21.py). Close the launcher first.
rem   AntiRevival Repair Icons 21.cmd           repairs (backs up the club database first)
rem   AntiRevival Repair Icons 21.cmd --check   only reports
for /f "usebackq delims=" %%d in (`powershell -NoProfile -Command "(Get-Content (Join-Path $env:LOCALAPPDATA 'AntiRevival\LocalFUT\components\active.json') | ConvertFrom-Json).directory"`) do set ARDIR=%%d
"%LOCALAPPDATA%\AntiRevival\LocalFUT\components\%ARDIR%\python\python.exe" -I "%~dp0repair-icons21.py" %*
pause
