@echo off
chcp 65001 >nul
title RimTurbo 1.7 — Steam Workshop Safe Upload Assistant
set "MOD_ROOT=%~dp0.."
for %%I in ("%MOD_ROOT%") do set "MOD_ROOT=%%~fI"
copy /Y "%~dp0Prepare-Workshop.ps1" "%TEMP%\RimTurbo-Prepare-Workshop.ps1" >nul
cd /d "%TEMP%"
powershell -NoProfile -ExecutionPolicy Bypass -File "%TEMP%\RimTurbo-Prepare-Workshop.ps1" -InteractiveUpload -ModRoot "%MOD_ROOT%"
del /Q "%TEMP%\RimTurbo-Prepare-Workshop.ps1" >nul 2>&1
echo.
pause
