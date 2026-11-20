# Build script for Mouse and Key Press Counter & Installer
$ErrorActionPreference = "Stop"

$root = $PSScriptRoot
$msbuild = "C:\Windows\Microsoft.NET\Framework64\v4.0.30319\MSBuild.exe"
$csc = "C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe"

Write-Host "Building Mouse and Key Press Counter (Release x64)..." -ForegroundColor Cyan
& $msbuild "$root\src\MouseAndKeyCounter.csproj" /p:Configuration=Release /p:Platform=x64 /v:minimal

if ($LASTEXITCODE -ne 0) {
    Write-Error "Failed to build MouseAndKeyCounter.csproj"
    exit 1
}

Write-Host "Building standalone Setup.exe installer..." -ForegroundColor Cyan
& $csc /target:winexe /platform:x64 /optimize+ `
    /win32icon:"$root\src\Resources\app.ico" `
    /res:"$root\bin\Release\MouseAndKeyCounter.exe,AppExecutable" `
    /res:"$root\src\Resources\app.ico,AppIcon" `
    /r:System.dll,System.Drawing.dll,System.Windows.Forms.dll,Microsoft.CSharp.dll `
    /out:"$root\Setup.exe" "$root\installer\Setup.cs"

if ($LASTEXITCODE -ne 0) {
    Write-Error "Failed to compile Setup.exe"
    exit 1
}

Write-Host "Build complete! Setup.exe is ready." -ForegroundColor Green

