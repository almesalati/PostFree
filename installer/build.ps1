# Publishes the desktop app (self-contained win-x64, ReadyToRun): the Inno Setup installer and the portable single-file exe.
#   pwsh installer/build.ps1 [-Version 1.2.3] [-Part all|installer|portable]
# Output: artifacts/installer/PostFree-<version>-win-x64-setup.exe and the portable PostFree-<version>-win-x64.exe
# -Part builds one of the two (CI runs them as parallel jobs).
param([string]$Version = '1.0.0', [ValidateSet('all', 'installer', 'portable')][string]$Part = 'all')
$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot
$out = "$root/artifacts/installer"

if ($Part -ne 'portable') {
    $publish = "$root/artifacts/publish/desktop"
    if (Test-Path $publish) { Remove-Item -Recurse -Force $publish }
    # Installed app: plain files (no single-file extraction at startup).
    dotnet publish "$root/src/PostFree.Avalonia/PostFree.Avalonia.csproj" -c Release -r win-x64 --self-contained -p:PublishReadyToRun=true `
        -p:PublishSingleFile=false -p:Version=$Version -p:SatelliteResourceLanguages=en -o $publish
    if ($LASTEXITCODE) { throw 'dotnet publish failed' }

    $iscc = (Get-Command iscc -ErrorAction SilentlyContinue).Source
    if (-not $iscc) {
        $iscc = "${env:ProgramFiles(x86)}\Inno Setup 6\ISCC.exe", "$env:LOCALAPPDATA\Programs\Inno Setup 6\ISCC.exe" |
            Where-Object { Test-Path $_ } | Select-Object -First 1
    }
    if (-not $iscc) { throw 'Inno Setup 6 not found (winget install JRSoftware.InnoSetup)' }
    & $iscc "/DPublishDir=$publish" "/DAppVersion=$Version" "$PSScriptRoot/PostFree.iss"
    if ($LASTEXITCODE) { throw 'ISCC failed' }
}

if ($Part -ne 'installer') {
    # Portable build: the same app as one self-contained exe, next to the installer.
    # NOTE: native libraries self-extract to %TEMP%\.net on first start, so the first launch is slower than the installed app's.
    $single = "$root/artifacts/publish/single"
    if (Test-Path $single) { Remove-Item -Recurse -Force $single }
    dotnet publish "$root/src/PostFree.Avalonia/PostFree.Avalonia.csproj" -c Release -r win-x64 --self-contained -p:PublishReadyToRun=true `
        -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:DebugType=none `
        -p:Version=$Version -p:SatelliteResourceLanguages=en -o $single
    if ($LASTEXITCODE) { throw 'dotnet publish (single file) failed' }
    New-Item -ItemType Directory -Force $out | Out-Null
    Copy-Item "$single/PostFree.exe" "$out/PostFree-$Version-win-x64.exe" -Force
}
