@echo off
chcp 65001 >nul
title RimTurbo 1.7 - Steam Workshop Safe Upload Assistant
set "MOD_ROOT=%~dp0.."
for %%I in ("%MOD_ROOT%") do set "MOD_ROOT=%%~fI"
set "TMP_PS1=%TEMP%\RimTurbo-Prepare-%RANDOM%%RANDOM%.ps1"
copy /Y "%~dp0Prepare-Workshop.ps1" "%TMP_PS1%" >nul
cd /d "%TEMP%"
powershell -NoProfile -ExecutionPolicy Bypass -File "%TMP_PS1%" -InteractiveUpload -ModRoot "%MOD_ROOT%"
set "ERR=%ERRORLEVEL%"
del /Q "%TMP_PS1%" >nul 2>&1
echo.
pause
exit /b %ERR%
