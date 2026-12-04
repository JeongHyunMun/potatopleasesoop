@echo off
rem Build the shared (token-less) streamer package from the current mod source.
rem Output: installer\out\PotatoDonation-public.zip
chcp 65001 >nul
powershell.exe -NoProfile -ExecutionPolicy Bypass -File "%~dp0make-package.ps1"
echo.
if exist "%~dp0out\PotatoDonation-public.zip" if not defined PP_NO_EXPLORER explorer.exe /select,"%~dp0out\PotatoDonation-public.zip"
if not defined PP_NO_EXPLORER pause
