@echo off
setlocal
if /i "%~1"=="/u" goto uninstall
powershell -NoProfile -ExecutionPolicy Bypass -File "%~dp0install.ps1"
goto done
:uninstall
powershell -NoProfile -ExecutionPolicy Bypass -File "%~dp0install.ps1" -Uninstall
:done
echo.
pause
