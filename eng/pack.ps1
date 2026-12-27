#Requires -Version 7.3
[CmdletBinding()]
param(
    [switch] $RequireAllRuntimes,
    [switch] $IncludeAndroid,
    [switch] $NoRestore,
    [string] $Version,
    [string] $OutputDirectory = "$PSScriptRoot/../artifacts/packages"
)

$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
. "$PSScriptRoot/npm.ps1"
. "$PSScriptRoot/test-msi-resources.ps1"
$output = [IO.Path]::GetFullPath($OutputDirectory)
Push-Location "$PSScriptRoot/.."
try {
    $options = @('-c', 'Release', '-m:1', '-p:UseSharedCompilation=false', '-o', $output)
    if ($NoRestore) { $options += '--no-restore' }
    if ($RequireAllRuntimes) { $options += '-p:SharpiteRequireAllRuntimes=true' }
    if ($Version) { $options += "-p:Version=$Version" }
    else { $Version = dotnet msbuild src/Sharpite/Sharpite.csproj -getProperty:PackageVersion -nologo | Select-Object -Last 1 }

    $expected = @{
        Sharpite = @('RUST-NOTICES.txt', 'lib/net11.0/Sharpite.dll', 'lib/net11.0/Sharpite.xml', 'build/Sharpite.targets',
            'tools/generator/Sharpite.Generator.dll', 'tools/runner/Sharpite.Cli.dll', 'tools/runner/System.CommandLine.dll',
            'build/sharpite.ico', 'build/sharpite.png', 'build/SharpiteAutomation.cs', 'notices/typebox/license', 'tools/runner/de/System.CommandLine.resources.dll')
        'Sharpite.Razor' = @('lib/net11.0/Sharpite.Razor.dll', 'lib/net11.0/Sharpite.Razor.xml',
            'buildTransitive/Sharpite.Razor.targets', 'buildTransitive/blazor.webview.js', 'notices/blazor/THIRD-PARTY-NOTICES.txt')
        'Sharpite.WebHost' = @('lib/net11.0/Sharpite.WebHost.dll', 'lib/net11.0/Sharpite.WebHost.xml')
        'Sharpite.Cli' = @('tools/net11.0/any/DotnetToolSettings.xml', 'tools/net11.0/any/Sharpite.Cli.dll',
            'tools/net11.0/any/System.CommandLine.dll')
        'Sharpite.Templates' = @('content/.template.config/template.json', 'content/.template.config/ide.host.json',
            'content/android/.template.config/template.json', 'content/android/.template.config/dotnetcli.host.json')
        'Sharpite.Android' = @('lib/net11.0-android37.0/Sharpite.Android.dll', 'lib/net11.0-android37.0/Sharpite.Android.xml')
    }
    foreach ($id in 'Sharpite', 'Sharpite.Cli') {
        $expected[$id] += @('notices/Svg-LICENSE.txt', 'notices/Svg.Skia-LICENSE.txt', 'notices/ExCSS-LICENSE.txt',
            'notices/skia/LICENSE.txt', 'notices/skia/THIRD-PARTY-NOTICES.txt')
    }
    $tool = 'tools/net11.0/any'
    $expected['Sharpite.Cli'] += @("$tool/runtimes/win-x86/native/libSkiaSharp.dll", "$tool/runtimes/win-x64/native/libSkiaSharp.dll",
        "$tool/runtimes/win-arm64/native/libSkiaSharp.dll", "$tool/runtimes/linux-x64/native/libSkiaSharp.so",
        "$tool/runtimes/linux-arm64/native/libSkiaSharp.so", "$tool/runtimes/osx/native/libSkiaSharp.dylib")
    if ($RequireAllRuntimes) {
        $expected.Sharpite += @('runtimes/win-x64/native/sharpite_native.dll', 'runtimes/win-arm64/native/sharpite_native.dll',
            'runtimes/win-x86/native/sharpite_native.dll', 'tools/update/win-x86/sharpite_update.exe',
            'runtimes/linux-x64/native/libsharpite_native.so', 'runtimes/linux-arm64/native/libsharpite_native.so',
            'runtimes/osx-x64/native/libsharpite_native.dylib', 'runtimes/osx-arm64/native/libsharpite_native.dylib',
            'tools/update/win-x64/sharpite_update.exe', 'tools/update/win-arm64/sharpite_update.exe',
            'notices/webview2/NOTICE.txt', 'notices/webview2/LICENSE.txt')
    }

    $packageIds = @('Sharpite', 'Sharpite.Razor', 'Sharpite.WebHost', 'Sharpite.Cli', 'Sharpite.Templates')
    if ($IncludeAndroid) { $packageIds += 'Sharpite.Android' }
    foreach ($id in $packageIds) {
        $project = if ($id -eq 'Sharpite.Templates') { "templates/$id.csproj" } else { "src/$id/$id.csproj" }
        dotnet pack $project @options
        $zip = [IO.Compression.ZipFile]::OpenRead("$output/$id.$Version.nupkg")
        try {
            foreach ($path in @('LICENSE', 'README.md', 'sharpite.png', 'THIRD-PARTY-NOTICES.md') + $expected[$id]) {
                if (!$zip.GetEntry($path).Length) { throw "$id is missing $path." }
            }
            if ($id -in 'Sharpite', 'Sharpite.Cli') {
                $cliPath = if ($id -eq 'Sharpite') { 'tools/runner/Sharpite.Cli.dll' } else { 'tools/net11.0/any/Sharpite.Cli.dll' }
                $cli = [IO.MemoryStream]::new()
                try {
                    $content = $zip.GetEntry($cliPath).Open()
                    try { $content.CopyTo($cli) } finally { $content.Dispose() }
                    Assert-MsiResources $cli.ToArray() -RequireAll:$RequireAllRuntimes
                } finally { $cli.Dispose() }
            }
            if ($id -eq 'Sharpite') {
                foreach ($architecture in 'x64', 'arm64') {
                    $linux = $zip.GetEntry("runtimes/linux-$architecture/native/libsharpite_native.so")
                    if ($linux) {
                        $header = [byte[]]::new(20)
                        $content = $linux.Open()
                        try { $content.ReadExactly($header, 0, $header.Length) } finally { $content.Dispose() }
                        # ELF64, little-endian, shared object, EM_X86_64 or EM_AARCH64.
                        $machine = if ($architecture -eq 'arm64') { 183 } else { 62 }
                        if ([Convert]::ToHexString($header, 0, 6) -ne '7F454C460201' -or
                            $header[16] -ne 3 -or $header[17] -ne 0 -or $header[18] -ne $machine -or $header[19] -ne 0) {
                            throw "$($linux.FullName) is not a linux-$architecture shared object."
                        }
                    }
                }
                foreach ($architecture in 'x86', 'x64', 'arm64') {
                    $adapter = $zip.GetEntry("runtimes/win-$architecture/native/sharpite_native.dll")
                    if ($adapter) {
                        foreach ($notice in 'LICENSE.txt', 'NOTICE.txt') {
                            if (!$zip.GetEntry("notices/webview2/$notice").Length) { throw "Missing WebView2 $notice." }
                        }
                    }
                    $expectedMachine = if ($architecture -eq 'arm64') { [Reflection.PortableExecutable.Machine]::Arm64 }
                        elseif ($architecture -eq 'x86') { [Reflection.PortableExecutable.Machine]::I386 }
                        else { [Reflection.PortableExecutable.Machine]::Amd64 }
                    foreach ($entry in @($adapter, $zip.GetEntry("tools/update/win-$architecture/sharpite_update.exe"))) {
                        if (!$entry) { continue }
                        $image = [IO.MemoryStream]::new()
                        try {
                            $content = $entry.Open()
                            try { $content.CopyTo($image) } finally { $content.Dispose() }
                            $image.Position = 0
                            $pe = [Reflection.PortableExecutable.PEReader]::new($image)
                            try {
                                if ($pe.PEHeaders.CoffHeader.Machine -ne $expectedMachine) {
                                    throw "$($entry.FullName) is not a $expectedMachine image."
                                }
                            } finally { $pe.Dispose() }
                        } finally { $image.Dispose() }
                    }
                }
            }
            if ($id -eq 'Sharpite.Templates') {
                if ($zip.Entries.FullName -match '(^|/)vendor/|\.tgz$') { throw 'Templates must use npm dependencies.' }
                foreach ($frontend in 'vite', 'vue', 'react', 'svelte', 'razor-interop') {
                    $reader = [IO.StreamReader]::new($zip.GetEntry("content/$frontend/frontend/package.json").Open())
                    try { $json = $reader.ReadToEnd() } finally { $reader.Dispose() }
                    $manifest = $json | ConvertFrom-Json
                    if ($manifest.devDependencies.'@sharpite/vite' -cne $Version -or $json -match 'file:|\.tgz|0\.0\.0-sharpite' -or
                        $manifest.scripts.sharpite -cne "dotnet tool exec Sharpite.Cli@$Version --" -or !$manifest.scripts.dev -or
                        ($frontend -eq 'razor-interop' -and $manifest.dependencies.'@sharpite/razor-interop' -cne $Version)) {
                        throw "Expected npm $Version references in the $frontend template."
                    }
                }
                $starters = @($zip.Entries.FullName -match '/StarterProject\.csproj$')
                if ($starters.Count -ne 6 -or !$zip.GetEntry('content/Sharpite.Plugin/.template.config/template.json')) {
                    throw "Unexpected starter projects in package: $starters"
                }
                foreach ($name in 'html', 'vite', 'razor', 'razor-interop', 'android', 'Sharpite.Plugin') {
                    if (!$zip.GetEntry("content/$name/StarterProject.csproj")) { throw "Missing $name starter." }
                }
            }
            $reader = [IO.StreamReader]::new($zip.GetEntry("$id.nuspec").Open())
            try { $metadata = ([xml]$reader.ReadToEnd()).package.metadata } finally { $reader.Dispose() }
            if ($metadata.id -ne $id -or $metadata.version -ne $Version -or $metadata.license.InnerText -ne 'MIT' -or
                $metadata.icon -ne 'sharpite.png' -or $metadata.readme -ne 'README.md' -or !$metadata.tags -or
                $metadata.repository.url -notmatch 'github.com/ShadowNineX/Sharpite(\.git)?$') {
                throw "Incorrect metadata in $id."
            }
            if ($env:GITHUB_SHA -and $metadata.repository.commit -ne $env:GITHUB_SHA) {
                throw "Incorrect source commit in $id."
            }
            if ($id -eq 'Sharpite.Android') {
                $dependency = $metadata.dependencies.group.dependency
                if ($dependency.id -cne 'Sharpite' -or $dependency.version -cne $Version) {
                    throw "Expected Sharpite $Version as the Android adapter dependency."
                }
            }
            if ($zip.Entries.FullName -match '(^|/)(node_modules|obj|bin|chromium)/|(^|/)\.env($|\.)') {
                throw "Unexpected build outputs in $id."
            }
        } finally { $zip.Dispose() }
        if ($id -in 'Sharpite', 'Sharpite.Razor', 'Sharpite.WebHost' -and !(Test-Path -LiteralPath "$output/$id.$Version.snupkg")) {
            throw "Missing symbols for $id."
        }
        Write-Host "PASS: $id $Version package metadata and contents"
    }
    $commit = if ($env:GITHUB_SHA) { $env:GITHUB_SHA } else { git rev-parse HEAD }
    New-NpmArchives $output $Version $commit
    Assert-NpmArchives $output $Version $commit
} finally { Pop-Location }
