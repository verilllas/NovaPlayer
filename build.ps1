# Build Nova Player into an exe (+ optional installer NovaPlayer-Setup.exe)
# Run:  powershell -ExecutionPolicy Bypass -File .\build.ps1
param(
    [ValidateSet("x64","ARM64")] [string]$Platform = "x64"
)

$ErrorActionPreference = "Stop"
$rid = "win-" + $Platform.ToLower()

Write-Host "==> Publishing ($rid)..." -ForegroundColor Cyan
if (Test-Path publish) { Remove-Item publish -Recurse -Force }

dotnet publish NovaPlayer.csproj -c Release -r $rid -p:Platform=$Platform --self-contained true -p:PublishReadyToRun=true -o publish
if ($LASTEXITCODE -ne 0) { throw "dotnet publish failed" }

Write-Host ""
Write-Host "DONE: .\publish\NovaPlayer.exe (runs without installing .NET or Windows App SDK)" -ForegroundColor Green

# Installer (needs Inno Setup 6:  winget install JRSoftware.InnoSetup)
$candidates = @(
    "${env:ProgramFiles(x86)}\Inno Setup 6\ISCC.exe",
    "$env:ProgramFiles\Inno Setup 6\ISCC.exe",
    "$env:LOCALAPPDATA\Programs\Inno Setup 6\ISCC.exe"
)
$iscc = $candidates | Where-Object { Test-Path $_ } | Select-Object -First 1

if ($iscc) {
    Write-Host "==> Building installer..." -ForegroundColor Cyan
    & $iscc installer.iss
    Write-Host "Installer: .\installer\NovaPlayer-Setup.exe" -ForegroundColor Green
}
else {
    Write-Host "Inno Setup not found - installer skipped. Install it with: winget install JRSoftware.InnoSetup" -ForegroundColor Yellow
}
