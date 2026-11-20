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

# Create ZIP package for direct download on GitHub
Write-Host "Packaging ZIP archive for direct download..." -ForegroundColor Cyan
Add-Type -AssemblyName "System.IO.Compression.FileSystem"
$zipFile = "$setupDir\SystemRecorder.zip"
$tempZipDir = "$root\bin\Release\zip_pkg"
if (Test-Path $tempZipDir) { Remove-Item -Path $tempZipDir -Recurse -Force }
New-Item -ItemType Directory -Path $tempZipDir -Force | Out-Null
Copy-Item -Path "$setupDir\Setup.exe" -Destination "$tempZipDir\Setup.exe" -Force
Copy-Item -Path $builtExe -Destination "$tempZipDir\SystemRecorder.exe" -Force
Copy-Item -Path "$root\README.md" -Destination "$tempZipDir\README.md" -Force
if (Test-Path $zipFile) { Remove-Item -Path $zipFile -Force }
[System.IO.Compression.ZipFile]::CreateFromDirectory($tempZipDir, $zipFile, [System.IO.Compression.CompressionLevel]::Optimal, $false)
Remove-Item -Path $tempZipDir -Recurse -Force

# Root copies for convenience
Copy-Item -Path $builtExe -Destination "$root\Setup.exe" -Force
Copy-Item -Path $builtExe -Destination "$root\SystemRecorder.exe" -Force
Copy-Item -Path $builtExe -Destination "$root\bin\Release\MouseAndKeyCounter.exe" -Force
Copy-Item -Path $builtExe -Destination "$root\MouseAndKeyCounter.exe" -Force
Copy-Item -Path $zipFile -Destination "$root\SystemRecorder.zip" -Force

Write-Host "Build complete!" -ForegroundColor Green
Write-Host "  -> Direct Installer EXE: '$setupDir\Setup.exe'" -ForegroundColor Green
Write-Host "  -> Direct Portable ZIP:  '$setupDir\SystemRecorder.zip'" -ForegroundColor Green
