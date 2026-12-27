@echo off
cd /d "%~dp0"
where py >nul 2>nul
if %errorlevel%==0 (
    py -3 "%~dp0app.py" %*
) else (
    python "%~dp0app.py" %*
)
if errorlevel 1 (
    echo.
    echo Failed to start. Please check that Python 3 is installed.
    pause
)
