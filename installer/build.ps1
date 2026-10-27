# Publishes the desktop app (self-contained win-x64, ReadyToRun) and compiles the Inno Setup installer.
#   pwsh installer/build.ps1 [-Version 1.2.3]
# Output: artifacts/installer/PostFree-<version>-win-x64-setup.exe
param([string]$Version = '1.0.0')
$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot
$publish = "$root/artifacts/publish/desktop"

if (Test-Path $publish) { Remove-Item -Recurse -Force $publish }
dotnet publish "$root/src/PostFree.Avalonia/PostFree.Avalonia.csproj" -c Release -r win-x64 --self-contained -p:PublishReadyToRun=true `
    -p:Version=$Version -p:SatelliteResourceLanguages=en -o $publish
if ($LASTEXITCODE) { throw 'dotnet publish failed' }

$iscc = (Get-Command iscc -ErrorAction SilentlyContinue).Source
if (-not $iscc) {
    $iscc = "${env:ProgramFiles(x86)}\Inno Setup 6\ISCC.exe", "$env:LOCALAPPDATA\Programs\Inno Setup 6\ISCC.exe" |
        Where-Object { Test-Path $_ } | Select-Object -First 1
}
if (-not $iscc) { throw 'Inno Setup 6 not found (winget install JRSoftware.InnoSetup)' }
& $iscc "/DPublishDir=$publish" "$PSScriptRoot/PostFree.iss"
if ($LASTEXITCODE) { throw 'ISCC failed' }
