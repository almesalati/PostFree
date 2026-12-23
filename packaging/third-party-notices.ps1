# Regenerates THIRD-PARTY-NOTICES.txt from what PostFree ships: the NuGet packages in the desktop app's and the server's
# Release .deps.json (their own license and notice files, or license expression and copyright), plus the bundled .NET
# runtime, fonts, icons and the server image's git. Run after changing dependencies and commit the result:
#   pwsh packaging/third-party-notices.ps1
# Needs network access: the standard license texts (SPDX), and the notices PDFium and HtmlRenderer leave out of their packages.
$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot
$nuget = ((dotnet nuget locals global-packages --list) -replace '^global-packages:\s*', '').Trim()

$targets = [ordered]@{
    'desktop app' = @{ Project = 'src/PostFree.Avalonia'; Deps = 'src/PostFree.Avalonia/bin/Release/net10.0/PostFree.deps.json' }
    'server'      = @{ Project = 'src/PostFree.Server'; Deps = 'src/PostFree.Server/bin/Release/net10.0/PostFree.Server.deps.json' }
}

# Package id/version -> the products that ship it.
$shipped = [ordered]@{}
foreach ($product in $targets.Keys) {
    dotnet build "$root/$($targets[$product].Project)" -c Release -v quiet -nologo | Out-Null
    if ($LASTEXITCODE) { throw "build failed: $($targets[$product].Project)" }
    $deps = Get-Content "$root/$($targets[$product].Deps)" -Raw | ConvertFrom-Json
    foreach ($lib in $deps.libraries.PSObject.Properties | Where-Object { $_.Value.type -eq 'package' }) {
        if (-not $shipped.Contains($lib.Name)) { $shipped[$lib.Name] = [Collections.Generic.List[string]]::new() }
        $shipped[$lib.Name].Add($product)
    }
}

function Read-Text([string]$path) { ((Get-Content $path -Raw) -replace "`r`n", "`n").Trim() }

$components = [Collections.Generic.List[object]]::new()
foreach ($key in $shipped.Keys | Sort-Object) {
    $id, $version = $key -split '/'
    $dir = Join-Path $nuget "$($id.ToLowerInvariant())/$version"
    [xml]$nuspec = Get-Content (Get-ChildItem $dir -Filter *.nuspec | Select-Object -First 1).FullName
    $m = $nuspec.package.metadata
    $licenseText = $null; $spdx = $null
    if ($m.license -and $m.license.type -eq 'file') { $licenseText = Read-Text (Join-Path $dir $m.license.'#text') }
    elseif ($m.license) { $spdx = $m.license.'#text' }
    $file = Get-ChildItem $dir -File | Where-Object Name -Match '^(licen[cs]e|copying)(\.(txt|md))?$' | Select-Object -First 1
    if (-not $licenseText -and $file) { $licenseText = Read-Text $file.FullName }
    if (-not $licenseText -and -not $spdx) { $licenseText = "See $($m.licenseUrl)" }
    $notices = Get-ChildItem $dir -File | Where-Object Name -Match '^(third-?party-?notices|notice)(\.(txt|md))?$' | Select-Object -First 1
    $components.Add([pscustomobject]@{
        Name = "$id $version"; Products = $shipped[$key] -join ', '
        Url = if ($m.projectUrl) { $m.projectUrl } else { $m.repository.url }
        # Some packages put a link in the copyright field ("See https://..."): name the authors instead.
        Copyright = if ($m.copyright -and $m.copyright -notmatch '^See ') { $m.copyright } else { "Copyright (c) $($m.authors)" }
        Spdx = $spdx; LicenseText = $licenseText
        Notices = if ($notices) { Read-Text $notices.FullName } else { $null }
    })
}

# Shipped without a NuGet package of their own (or under a different license than the package that carries them).
$runtimeDir = Get-ChildItem (Join-Path $nuget 'microsoft.netcore.app.runtime.win-x64') -Directory |
    Where-Object Name -Like '10.*' | Sort-Object { [version]($_.Name -replace '-.*$', '') } | Select-Object -Last 1
$gitVersion = (Select-String -Path "$root/docker/Dockerfile" -Pattern '^ARG GIT_VERSION=(.+)$').Matches[0].Groups[1].Value
$components.Add([pscustomobject]@{ Name = ".NET runtime $($runtimeDir.Name)"; Products = 'desktop app (self-contained packages), server image'
    Url = 'https://github.com/dotnet/runtime'; Copyright = 'Copyright (c) .NET Foundation and Contributors'; Spdx = 'MIT'; LicenseText = $null
    Notices = Read-Text (Join-Path $runtimeDir.FullName 'THIRD-PARTY-NOTICES.TXT') })
$components.Add([pscustomobject]@{ Name = 'JetBrains Mono 2.304 (font)'; Products = 'desktop app'; Url = 'https://github.com/JetBrains/JetBrainsMono'
    Copyright = 'Copyright 2020 The JetBrains Mono Project Authors'; Spdx = $null; Notices = $null
    LicenseText = Read-Text "$root/src/PostFree.Avalonia/Assets/Fonts/JetBrainsMono-OFL.txt" })
$components.Add([pscustomobject]@{ Name = 'Inter (font, via Avalonia.Fonts.Inter)'; Products = 'desktop app'; Url = 'https://github.com/rsms/inter'
    Copyright = 'Copyright (c) 2016 The Inter Project Authors'; Spdx = 'OFL-1.1'; LicenseText = $null; Notices = $null })
$components.Add([pscustomobject]@{ Name = 'Fluent UI System Icons (via FluentIcons.Avalonia)'; Products = 'desktop app'
    Url = 'https://github.com/microsoft/fluentui-system-icons'; Copyright = 'Copyright (c) 2020 Microsoft Corporation'; Spdx = 'MIT'
    LicenseText = $null; Notices = $null })
$components.Add([pscustomobject]@{ Name = "Git $gitVersion"; Products = 'server Docker image (/opt/git)'; Url = 'https://git-scm.com'
    Copyright = 'Copyright (C) Linus Torvalds and the Git contributors'; Spdx = 'GPL-2.0-only'; Notices = $null
    LicenseText = "Built unmodified from the release source, available at https://mirrors.edge.kernel.org/pub/software/scm/git/git-$gitVersion.tar.xz" })

# CryptoJS: the WordArray of require('crypto-js') in ScriptLibraries.cs follows its code.
$components.Add([pscustomobject]@{ Name = 'CryptoJS (parts, in the script libraries)'; Products = 'desktop app, server'; Url = 'https://github.com/brix/crypto-js'
    Copyright = "Copyright (c) 2009-2013 Jeff Mott`nCopyright (c) 2013-2016 Evan Vosberg"; Spdx = 'MIT'; LicenseText = $null; Notices = $null })

# Packages whose code has third-party notices the package itself doesn't carry: taken from their sources.
# HtmlRenderer: its repository got the notice after 12.0.0, so it is read at the commit that added it.
$html = $components | Where-Object Name -Like 'Avalonia.HtmlRenderer *'
$html.Notices = ((Invoke-RestMethod 'https://raw.githubusercontent.com/AvaloniaUI/Avalonia.HtmlRenderer/28ede58ff141af9de9a09c1a00849b19bff69ed1/THIRD-PARTY-NOTICES.txt') -replace "`r`n", "`n").Trim()

# PDFium: the release's licenses folder has PDFium's own license and those of the libraries built into it (the same on every OS).
$pdfium = @($components | Where-Object Name -Like 'bblanchon.PDFium.*')
$build = ($pdfium[0].Name -split '\.')[-1]
$temp = Join-Path ([IO.Path]::GetTempPath()) "postfree-pdfium-$build-$PID"
New-Item -ItemType Directory $temp | Out-Null
try {
    Invoke-WebRequest "https://github.com/bblanchon/pdfium-binaries/releases/download/chromium/$build/pdfium-win-x64.tgz" -OutFile "$temp/pdfium.tgz"
    Push-Location $temp
    try { tar -xzf pdfium.tgz } finally { Pop-Location }
    if ($LASTEXITCODE) { throw 'cannot unpack the PDFium release' }
    $files = @(Get-ChildItem "$temp/licenses" -File | Sort-Object Name)
    if ('pdfium.txt' -notin $files.Name) { throw 'the PDFium release has no licenses/pdfium.txt' }
    $text = ($files | ForEach-Object { "# $($_.BaseName)`n`n$(Read-Text $_.FullName)" }) -join "`n`n"
    foreach ($c in $pdfium) { $c.Notices = $text }
}
finally { Remove-Item -Recurse -Force $temp }

$rule = '-' * 80
$out = [Text.StringBuilder]::new()
[void]$out.Append(@"
PostFree third-party notices

PostFree (Copyright (c) 2026 Almesalati, MIT License) ships the components below. Each keeps its own license; their
copyright notices and license terms follow. Generated by packaging/third-party-notices.ps1 from the Release builds.

"@)

# One block per distinct copyright + license; package notice files are printed once each, at the end.
$noticeIds = [ordered]@{}
foreach ($group in $components | Group-Object { "$($_.Copyright)|$($_.Spdx)|$($_.LicenseText)" }) {
    $first = $group.Group[0]
    [void]$out.Append("`n$rule`n")
    foreach ($c in $group.Group) { [void]$out.Append("$($c.Name)  [$($c.Products)]`n") }
    if ($first.Url) { [void]$out.Append("$($first.Url)`n") }
    [void]$out.Append("$($first.Copyright)`n")
    if ($first.Spdx) { [void]$out.Append("License: $($first.Spdx) (full text under `"License texts`" below)`n") }
    if ($first.LicenseText) { [void]$out.Append("`n$($first.LicenseText)`n") }
    foreach ($c in $group.Group | Where-Object Notices) {
        if (-not $noticeIds.Contains($c.Notices)) { $noticeIds[$c.Notices] = [Collections.Generic.List[string]]::new() }
        $noticeIds[$c.Notices].Add($c.Name)
    }
}

[void]$out.Append("`n`n$('=' * 80)`nNotices bundled with the components above`n$('=' * 80)`n")
foreach ($text in $noticeIds.Keys) {
    [void]$out.Append("`n$rule`nFrom: $($noticeIds[$text] -join ', ')`n$rule`n`n$text`n")
}

[void]$out.Append("`n`n$('=' * 80)`nLicense texts`n$('=' * 80)`n")
# An expression ("Apache-2.0 OR MPL-2.0") needs each of its licenses' texts.
foreach ($id in $components.Spdx | Where-Object { $_ } | ForEach-Object { $_ -split '\s+(?:OR|AND|WITH)\s+' } | ForEach-Object { $_.Trim('(', ')', ' ') } | Sort-Object -Unique) {
    $text = (Invoke-RestMethod "https://raw.githubusercontent.com/spdx/license-list-data/main/text/$id.txt") -replace "`r`n", "`n"
    [void]$out.Append("`n$rule`n$id`n$rule`n`n$($text.Trim())`n")
}

[IO.File]::WriteAllText("$root/THIRD-PARTY-NOTICES.txt", $out.ToString(), [Text.UTF8Encoding]::new($false))
"THIRD-PARTY-NOTICES.txt: $($components.Count) components, $($noticeIds.Count) notice files"
