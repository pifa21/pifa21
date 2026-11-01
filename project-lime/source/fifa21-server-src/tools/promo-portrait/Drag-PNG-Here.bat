@echo off
rem Drag a PNG exported from the PIFA 21 promo portrait template onto this file. It asks for the card's resource id and
rem writes p<id>.dds (and its preview p<id>.png) into ultimateteam\runtime-source\ultimateteam21\custom-playerheads.
setlocal
if "%~1"=="" (
    echo Drag your exported promo portrait PNG onto this file.
    pause
    exit /b 2
)

set "PY="
for %%V in (3.13 3.12 3.14 3.11 3) do (
    if not defined PY (
        py -%%V -s -c "import PIL, numpy" >nul 2>&1 && set "PY=py -%%V"
    )
)
if not defined PY (
    echo No Python here has both Pillow and NumPy. Install them once with:
    echo     py -m pip install pillow numpy
    pause
    exit /b 3
)

set /p "RID=Card resource id (digits, e.g. 50527512): "
%PY% -s "%~dp0make_promo_portrait.py" "%~1" %RID% --install
pause
