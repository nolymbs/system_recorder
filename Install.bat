@echo off
setlocal
cd /d "%~dp0"

echo ===================================================
echo     System Recorder - Setup & Installation
echo ===================================================
echo.

if exist "Setup.exe" (
    echo Launching Setup...
    start "" "Setup.exe"
    exit /b 0
)

if exist "SystemRecorder.exe" (
    echo Launching SystemRecorder...
    start "" "SystemRecorder.exe" --setup
    exit /b 0
)

echo Executable not found. Running build script first...
powershell -ExecutionPolicy Bypass -File "%~dp0build.ps1"

if exist "Setup.exe" (
    start "" "Setup.exe"
) else (
    echo Error: Setup.exe could not be built.
    pause
)
