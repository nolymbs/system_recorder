# Build script for System Recorder & Setup Installer
$ErrorActionPreference = "Stop"

$root = $PSScriptRoot
$msbuild = "C:\Windows\Microsoft.NET\Framework64\v4.0.30319\MSBuild.exe"

Write-Host "Building System Recorder (Release x64)..." -ForegroundColor Cyan
& $msbuild "$root\src\MouseAndKeyCounter.csproj" /p:Configuration=Release /p:Platform=x64 /v:minimal

if ($LASTEXITCODE -ne 0) {
    Write-Error "Failed to build MouseAndKeyCounter.csproj"
    exit 1
}

$builtExe = "$root\bin\Release\SystemRecorder.exe"

if (-not (Test-Path $builtExe)) {
    Write-Error "Expected output binary not found: $builtExe"
    exit 1
}

Write-Host "Creating deployment executables (Setup.exe, SystemRecorder.exe)..." -ForegroundColor Cyan
# 1. Setup.exe in root (When executed, its filename triggers InstallerWindow mode)
Copy-Item -Path $builtExe -Destination "$root\Setup.exe" -Force

# 2. SystemRecorder.exe in root (Standalone direct application)
Copy-Item -Path $builtExe -Destination "$root\SystemRecorder.exe" -Force

# 3. MouseAndKeyCounter.exe copies for legacy compatibility
Copy-Item -Path $builtExe -Destination "$root\bin\Release\MouseAndKeyCounter.exe" -Force
Copy-Item -Path $builtExe -Destination "$root\MouseAndKeyCounter.exe" -Force

Write-Host "Build complete! 1 complete executable created as Setup.exe and SystemRecorder.exe." -ForegroundColor Green
