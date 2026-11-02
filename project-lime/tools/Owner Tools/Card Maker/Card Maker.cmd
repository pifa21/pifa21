@echo off
rem Anti Revival Card Maker: add a FIFA 21 card from a PNG (image, design, player, rating), test it and deploy it to the VPS.
rem Needs Python 3.14 with Pillow and NumPy, the .NET 10 SDK and the owner's SSH key (%USERPROFILE%\.ssh\antirevival_vps).
start "" pyw -3.14 "%~dp0card_maker.py"
