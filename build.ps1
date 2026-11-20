# Build script for System Recorder & Single Setup Installer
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

Write-Host "Preparing single installation file in setup folder..." -ForegroundColor Cyan
# 1. Setup folder with EXACTLY 1 single installation file
$setupDir = "$root\setup"
if (-not (Test-Path $setupDir)) {
    New-Item -ItemType Directory -Path $setupDir -Force | Out-Null
}

# Clean any existing files in setup/ to ensure only 1 single file exists
Get-ChildItem -Path $setupDir -File | Remove-Item -Force

# The single standalone installation file
Copy-Item -Path $builtExe -Destination "$setupDir\Setup.exe" -Force

# Root copies for convenience
Copy-Item -Path $builtExe -Destination "$root\Setup.exe" -Force
Copy-Item -Path $builtExe -Destination "$root\SystemRecorder.exe" -Force
Copy-Item -Path $builtExe -Destination "$root\bin\Release\MouseAndKeyCounter.exe" -Force
Copy-Item -Path $builtExe -Destination "$root\MouseAndKeyCounter.exe" -Force

Write-Host "Build complete! Exactly 1 single installation file created at: '$setupDir\Setup.exe'." -ForegroundColor Green
