# Publishes a desktop app (self-contained win-x64, ReadyToRun) and compiles the Inno Setup installer.
#   pwsh installer/build.ps1 [-Version 1.2.3] [-App Wpf|Avalonia]
# Output: artifacts/installer/PostFree-<version>-win-x64-setup.exe (Wpf)
#         artifacts/installer/PostFree-Avalonia-<version>-win-x64-setup.exe (Avalonia; installs side by side with Wpf)
param([string]$Version = '1.0.0', [ValidateSet('Wpf', 'Avalonia')][string]$App = 'Wpf')
$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot

if ($App -eq 'Avalonia') {
    $project = "$root/src/PostFree.Avalonia/PostFree.Avalonia.csproj"
    $publish = "$root/artifacts/publish/avalonia"
    # Its own AppId, so it never upgrades or uninstalls the WPF app. Never change it either.
    $defines = '/DAppName=PostFree (Avalonia)', '/DAppExe=PostFree.Avalonia.exe',
        '/DAppId={{DA6FB717-4CA8-4905-81ED-0BA4624E8051}', '/DSetupName=PostFree-Avalonia'
} else {
    $project = "$root/src/PostFree.Desktop/PostFree.Desktop.csproj"
    $publish = "$root/artifacts/publish/desktop"
    $defines = @()
}

if (Test-Path $publish) { Remove-Item -Recurse -Force $publish }
dotnet publish $project -c Release -r win-x64 --self-contained -p:PublishReadyToRun=true `
    -p:Version=$Version -p:SatelliteResourceLanguages=en -o $publish
if ($LASTEXITCODE) { throw 'dotnet publish failed' }

$iscc = (Get-Command iscc -ErrorAction SilentlyContinue).Source
if (-not $iscc) {
    $iscc = "${env:ProgramFiles(x86)}\Inno Setup 6\ISCC.exe", "$env:LOCALAPPDATA\Programs\Inno Setup 6\ISCC.exe" |
        Where-Object { Test-Path $_ } | Select-Object -First 1
}
if (-not $iscc) { throw 'Inno Setup 6 not found (winget install JRSoftware.InnoSetup)' }
& $iscc @defines "/DPublishDir=$publish" "$PSScriptRoot/PostFree.iss"
if ($LASTEXITCODE) { throw 'ISCC failed' }
