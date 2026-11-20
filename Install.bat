@echo off
setlocal
cd /d "%~dp0"

echo ===================================================
echo     Mouse and Key Press Counter - Setup
echo ===================================================
echo.

if exist "Setup.exe" (
    echo Launching Setup...
    start "" "Setup.exe"
    exit /b 0
)

echo Setup.exe not found. Running build script first...
powershell -ExecutionPolicy Bypass -File "%~dp0build.ps1"

if exist "Setup.exe" (
    start "" "Setup.exe"
) else (
    echo Error: Setup.exe could not be built.
    pause
)

