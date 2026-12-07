@echo off
chcp 65001 >nul
title RimTurbo 1.7 — Steam Workshop Safe Upload Assistant
powershell -NoProfile -ExecutionPolicy Bypass -File "%~dp0Prepare-Workshop.ps1" -InteractiveUpload
echo.
pause
