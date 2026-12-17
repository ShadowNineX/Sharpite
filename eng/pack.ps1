#Requires -Version 7.3
[CmdletBinding()]
param(
    [switch] $RequireAllRuntimes,
    [switch] $NoRestore,
    [string] $Version,
    [string] $OutputDirectory = "$PSScriptRoot/../artifacts/packages"
)

$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
. "$PSScriptRoot/npm.ps1"
$output = [IO.Path]::GetFullPath($OutputDirectory)
Push-Location "$PSScriptRoot/.."
try {
    $options = @('-c', 'Release', '-m:1', '-p:UseSharedCompilation=false', '-o', $output)
    if ($NoRestore) { $options += '--no-restore' }
    if ($RequireAllRuntimes) { $options += '-p:SharpiteRequireAllRuntimes=true' }
    if ($Version) { $options += "-p:Version=$Version" }
    else { $Version = dotnet msbuild src/Sharpite/Sharpite.csproj -getProperty:PackageVersion -nologo | Select-Object -Last 1 }

    $expected = @{
        Sharpite = @('lib/net11.0/Sharpite.dll', 'lib/net11.0/Sharpite.xml', 'build/Sharpite.targets',
            'tools/generator/Sharpite.Generator.dll', 'tools/runner/Sharpite.Cli.dll', 'tools/runner/System.CommandLine.dll',
            'build/sharpite.ico', 'build/sharpite.png', 'notices/typebox/license', 'tools/runner/de/System.CommandLine.resources.dll')
        'Sharpite.Razor' = @('lib/net11.0/Sharpite.Razor.dll', 'lib/net11.0/Sharpite.Razor.xml',
            'buildTransitive/Sharpite.Razor.targets', 'buildTransitive/blazor.webview.js', 'notices/blazor/THIRD-PARTY-NOTICES.txt')
        'Sharpite.Cli' = @('tools/net11.0/any/DotnetToolSettings.xml', 'tools/net11.0/any/Sharpite.Cli.dll',
            'tools/net11.0/any/System.CommandLine.dll')
        'Sharpite.Templates' = @('content/.template.config/template.json', 'content/.template.config/ide.host.json')
    }
    if ($RequireAllRuntimes) {
        $expected.Sharpite += @('runtimes/win-x64/native/sharpite_native.dll', 'runtimes/linux-x64/native/libsharpite_native.so',
            'runtimes/osx-x64/native/libsharpite_native.dylib', 'runtimes/osx-arm64/native/libsharpite_native.dylib',
            'notices/webview2/NOTICE.txt', 'notices/webview2/LICENSE.txt')
    }

    foreach ($id in 'Sharpite', 'Sharpite.Razor', 'Sharpite.Cli', 'Sharpite.Templates') {
        $project = if ($id -eq 'Sharpite.Templates') { "templates/$id.csproj" } else { "src/$id/$id.csproj" }
        dotnet pack $project @options
        $zip = [IO.Compression.ZipFile]::OpenRead("$output/$id.$Version.nupkg")
        try {
            foreach ($path in @('LICENSE', 'README.md', 'sharpite.png', 'THIRD-PARTY-NOTICES.md') + $expected[$id]) {
                if (!$zip.GetEntry($path).Length) { throw "$id is missing $path." }
            }
            if ($id -eq 'Sharpite' -and $zip.GetEntry('runtimes/win-x64/native/sharpite_native.dll')) {
                foreach ($notice in 'LICENSE.txt', 'NOTICE.txt') {
                    if (!$zip.GetEntry("notices/webview2/$notice").Length) { throw "Missing WebView2 $notice." }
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
                if ($starters.Count -ne 4) { throw "Unexpected starter projects in package: $starters" }
                foreach ($name in 'html', 'vite', 'razor', 'razor-interop') {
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
            if ($zip.Entries.FullName -match '(^|/)(node_modules|obj|bin|chromium)/|(^|/)\.env($|\.)') {
                throw "Unexpected build outputs in $id."
            }
        } finally { $zip.Dispose() }
        if ($id -in 'Sharpite', 'Sharpite.Razor' -and !(Test-Path -LiteralPath "$output/$id.$Version.snupkg")) {
            throw "Missing symbols for $id."
        }
        Write-Host "PASS: $id $Version package metadata and contents"
    }
    $commit = if ($env:GITHUB_SHA) { $env:GITHUB_SHA } else { git rev-parse HEAD }
    New-NpmArchives $output $Version $commit
    Assert-NpmArchives $output $Version $commit
} finally { Pop-Location }
