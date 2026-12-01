<#
.SYNOPSIS
  Builds GeoCam and packages it as an MSI.
.EXAMPLE
  .\build.ps1 -Version 1.0.1
#>
param(
    [string]$Version = "1.0.0",
    [string]$Configuration = "Release"
)
$ErrorActionPreference = "Stop"
$root    = $PSScriptRoot
$publish = Join-Path $root "artifacts\publish"
$msiOut  = Join-Path $root "artifacts\msi"

Remove-Item $publish, $msiOut -Recurse -Force -ErrorAction SilentlyContinue

Write-Host "Publishing GeoCam $Version (self-contained, win-x64)..." -ForegroundColor Cyan
dotnet publish "$root\src\GeoCam\GeoCam.csproj" `
    -c $Configuration -r win-x64 --self-contained true `
    -p:Version=$Version -p:PublishReadyToRun=true `
    -o $publish
if ($LASTEXITCODE -ne 0) { throw "dotnet publish failed" }

# Optional: sign the exe before packaging, e.g.
# signtool sign /fd SHA256 /tr http://timestamp.digicert.com /td SHA256 /a "$publish\GeoCam.exe"

Write-Host "Building MSI..." -ForegroundColor Cyan
dotnet build "$root\installer\GeoCam.Installer.wixproj" `
    -c $Configuration -p:ProductVersion=$Version -o $msiOut
if ($LASTEXITCODE -ne 0) { throw "MSI build failed" }

# Optional: sign the MSI too
# signtool sign /fd SHA256 /tr http://timestamp.digicert.com /td SHA256 /a "$msiOut\GeoCam-$Version-x64.msi"

Get-ChildItem "$msiOut\*.msi" | ForEach-Object { Write-Host "Built $($_.FullName)" -ForegroundColor Green }
