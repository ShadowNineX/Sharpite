# Run in a separate process to isolate the template engine and NuGet package cache.
param(
    [string] $Packages = "$PSScriptRoot/../artifacts/packages",
    [string] $Version,
    [switch] $RequireChromium,
    [switch] $SmokeWindowsX86,
    [Alias('SmokeWindowsSystem')][switch] $SmokeSystem
)

$ErrorActionPreference = 'Stop'
if ($SmokeWindowsX86 -and (!$SmokeSystem -or !$IsWindows)) {
    throw '-SmokeWindowsX86 requires -SmokeSystem on Windows.'
}
$PSNativeCommandUseErrorActionPreference = $true
$root = (Resolve-Path "$PSScriptRoot/..").Path
$packages = (Resolve-Path -LiteralPath $Packages).Path
$test = "$(Split-Path $packages -Parent)/consumers/$([Guid]::NewGuid().ToString('N'))"
$cache = if ($env:NUGET_PACKAGES) { $env:NUGET_PACKAGES } else { "$HOME/.nuget/packages" }
$env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'
if (!$Version) {
    $Version = dotnet msbuild "$root/templates/Sharpite.Templates.csproj" -p:Configuration=Release -getProperty:PackageVersion -nologo |
        Select-Object -Last 1
}
foreach ($id in 'Sharpite', 'Sharpite.Razor', 'Sharpite.WebHost', 'Sharpite.Cli', 'Sharpite.Templates') {
    if (!(Test-Path -LiteralPath "$packages/$id.$Version.nupkg")) { throw "Missing $id.$Version.nupkg in $packages." }
}
$env:DOTNET_CLI_HOME = "$test/home"
$env:DOTNET_GENERATE_ASPNET_CERTIFICATE = 'false'
$env:DOTNET_ADD_GLOBAL_TOOLS_TO_PATH = 'false'
$env:NUGET_PACKAGES = "$test/packages"
New-Item -ItemType Directory -Path $test | Out-Null
Set-Content "$test/Directory.Build.props" '<Project />'
$feed = [Security.SecurityElement]::Escape($packages)
$fallback = [Security.SecurityElement]::Escape($cache)
Set-Content "$test/NuGet.Config" @"
<configuration>
  <packageSources>
    <clear />
    <add key="preview" value="$feed" />
    <add key="cache" value="$fallback" />
  </packageSources>
  <packageSourceMapping>
    <packageSource key="preview"><package pattern="Sharpite" /><package pattern="Sharpite.*" /></packageSource>
    <packageSource key="cache"><package pattern="*" /></packageSource>
  </packageSourceMapping>
</configuration>
"@
$framework = Get-Item -LiteralPath "$packages/Sharpite.$Version.nupkg"
$archive = [IO.Compression.ZipFile]::OpenRead($framework.FullName)
try {
    if ($archive.Entries.FullName -match '(^|/)Microsoft\.CodeAnalysis[^/]*\.dll$') {
        throw 'Packaging SDK-specific Roslyn binaries prevents using this package on other platforms.'
    }
    foreach ($asset in 'build/sharpite.ico', 'build/sharpite.png') {
        if (!$archive.GetEntry($asset)) { throw "Missing default app icon $asset in the framework package." }
    }
} finally {
    $archive.Dispose()
}
# Exercise the same package ID and project creation commands used in the quick start.
Set-Location -LiteralPath $test
dotnet new install "Sharpite.Templates@$Version"
dotnet new list sharpite --language 'C#'
dotnet new sharpite --help
dotnet new sharpite --dry-run --no-restore --no-update-check -n DryRun -o "$test/DryRun"
if (Test-Path "$test/DryRun/DryRun.csproj") { throw 'Dry run wrote a project.' }
dotnet new sharpite-android --help
dotnet new sharpite-android -n 'Packaged.Android' --application-id org.sharpite.packaged --no-update-check
$android = [xml](Get-Content "$test/Packaged.Android/Packaged.Android.csproj" -Raw)
if ($android.Project.PropertyGroup.TargetFramework -cne 'net11.0-android' -or
    $android.Project.PropertyGroup.ApplicationId -cne 'org.sharpite.packaged' -or
    @($android.Project.ItemGroup.PackageReference).Count -ne 2 -or
    'Sharpite' -cnotin $android.Project.ItemGroup.PackageReference.Include -or
    'Sharpite.Android' -cnotin $android.Project.ItemGroup.PackageReference.Include -or
    @($android.Project.ItemGroup.PackageReference | Where-Object Version -CNE $Version).Count) {
    throw "Android starter did not generate the expected package references, target and application ID."
}
dotnet tool install Sharpite.Cli --version $Version --tool-path "$test/tools" --configfile "$test/NuGet.Config"
$cli = if ($IsWindows) { "$test/tools/sharpite.exe" } else { "$test/tools/sharpite" }
& $cli --help
Set-Content "$test/installed-icon.svg" '<svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 16 16"><circle cx="8" cy="8" r="6" fill="teal"/></svg>' -Encoding utf8
Set-Content "$test/installed-icon.json" '{"default":"installed-icon.svg"}' -Encoding utf8
& $cli icons "$test/installed-icon.json" --output "$test/installed-svg-icons"
if (!(Test-Path "$test/installed-svg-icons/icon.ico")) { throw 'Installed CLI did not generate an ICO from the SVG manifest.' }
$shellMarkers = @{
    bash = 'complete -o default'
    elvish = 'edit:completion:arg-completer[sharpite]'
    fish = 'complete -c sharpite'
    powershell = 'Register-ArgumentCompleter -Native'
    zsh = '#compdef sharpite'
}
foreach ($shell in $shellMarkers.Keys) {
    $script = (& $cli completions $shell) -join "`n"
    if (!$script.Contains($shellMarkers[$shell])) { throw "Missing completion script for $shell." }
}
if ((& $cli completions -s fish) -cnotcontains "complete -c sharpite -a '(__sharpite_complete)'") {
    throw 'The shell option alias did not generate Fish completions.'
}
if ('--runtime' -cnotin (& $cli __complete 'x--r' bundle appimage) -or
    '-d' -cnotin (& $cli __complete 'x-d' bindings) -or
    '--shell=powershell' -cnotin (& $cli __complete 'x--shell=po' completions) -or
    @(& $cli __complete 'x--' dev --).Count -or
    @(& $cli __complete 'xses').Count) {
    throw 'Unexpected CLI completion candidates.'
}
& $cli doctor
$viteFrontends = @('vite', 'react', 'vue', 'svelte', 'razor-interop')
foreach ($frontend in @('html', 'razor') + $viteFrontends) {
    $appName = "Example" + $frontend.Replace('-', '')
    $project = "$test/$appName"
    if ($frontend -eq 'html') {
        dotnet new sharpite -n "$appName" --no-update-check
        if (!(Test-Path "$project/obj/project.assets.json")) { throw 'Default starter did not restore.' }
    } else {
        dotnet new sharpite -n "$appName" -o $project --frontend $frontend --no-restore --no-update-check
        if (Test-Path "$project/obj/project.assets.json") { throw "$frontend ignored --no-restore." }
    }
    $definition = [xml](Get-Content "$project/$appName.csproj" -Raw)
    $expected = if ($frontend -in $viteFrontends) { 'Vite' } else { $frontend }
    if ($definition.Project.PropertyGroup.SharpiteFrontend -ne $expected) { throw "Wrong frontend for $frontend." }
    foreach ($reference in $definition.Project.ItemGroup.PackageReference) {
        if ($reference.Version -ne $Version) { throw "Expected $($reference.Include) $Version in the $frontend template." }
    }
    if (Test-Path "$project/wwwroot") { throw 'Unexpected wwwroot in project.' }
    & $cli bindings --project $project
    if (!(Test-Path "$project/obj/Sharpite/types/bindings.d.ts")) { throw "Missing $frontend declarations." }
    if ($frontend -notin 'razor', 'razor-interop') {
        if (!(Select-String -Quiet -SimpleMatch "namespace $appName;" "$project/backend/Greetings.cs") -or
            (Select-String -Quiet 'class Greetings' "$project/backend/Program.cs") -or
            !(Select-String -Quiet 'function greet\(' "$project/obj/Sharpite/types/bindings.d.ts")) {
            throw "Missing namespaced $frontend starter greeting or generated binding."
        }
    }
    if ($frontend -in $viteFrontends) {
        $layout = switch ($frontend) {
            'vite' { 'src/main.ts' }
            'react' { 'src/main.tsx'; 'src/components/GreetingForm.tsx' }
            'vue' { 'src/main.ts'; 'src/components/GreetingForm.vue'; 'src/composables/useGreeting.ts' }
            'svelte' { 'src/main.ts'; 'src/lib/components/GreetingForm.svelte' }
            'razor-interop' { 'src/main.ts'; 'src/interop/Counter.svelte'; 'src/interop/react.tsx'; 'src/interop/vue.ts' }
        }
        foreach ($file in @('tsconfig.json', 'tsconfig.app.json', 'tsconfig.node.json', 'src/styles/app.css') + $layout) {
            if (!(Test-Path -LiteralPath "$project/frontend/$file" -PathType Leaf)) {
                throw "The $frontend starter did not generate frontend/$file."
            }
        }
        $manifestPath = "$project/frontend/package.json"
        $json = Get-Content $manifestPath -Raw
        $manifest = $json | ConvertFrom-Json
        if ((Test-Path "$project/frontend/vendor") -or $json -match 'file:|\.tgz' -or
            $manifest.devDependencies.'@sharpite/vite' -cne $Version -or
            ($frontend -eq 'razor-interop' -and $manifest.dependencies.'@sharpite/razor-interop' -cne $Version)) {
            throw "Expected registry dependencies for $frontend $Version."
        }
        if ($frontend -in 'react', 'vue', 'svelte') {
            if ($manifest.dependencies.$frontend -eq $null -or $manifest.dependencies.'@sharpite/razor-interop' -or
                ($definition.Project.ItemGroup.PackageReference.Include -contains 'Sharpite.Razor')) {
                throw "Incorrect dependencies for the $frontend starter."
            }
        }
        # The registry cannot serve an unreleased version. Install the exact CI archives in this disposable app.
        $relative = [IO.Path]::GetRelativePath("$project/frontend", $packages).Replace('\', '/')
        $manifest.devDependencies.'@sharpite/vite' = "file:$relative/sharpite-vite-$Version.tgz"
        if ($frontend -eq 'razor-interop') {
            $manifest.dependencies.'@sharpite/razor-interop' = "file:$relative/sharpite-razor-interop-$Version.tgz"
        }
        try {
            $manifest | ConvertTo-Json -Depth 10 | Set-Content $manifestPath
            bun install --cwd "$project/frontend" --ignore-scripts --no-save
        } finally { Set-Content $manifestPath $json -NoNewline }
        foreach ($plugin in 'vite', 'razor-interop') {
            if ($plugin -eq 'razor-interop' -and $frontend -ne 'razor-interop') { continue }
            $installed = Get-Content "$project/frontend/node_modules/@sharpite/$plugin/package.json" -Raw | ConvertFrom-Json
            if ($installed.version -cne $Version -or ($env:GITHUB_SHA -and $installed.sharpiteCommit -cne $env:GITHUB_SHA)) {
                throw "Wrong @sharpite/$plugin package in $frontend."
            }
        }
        if (!(Test-Path "$project/frontend/node_modules/@sharpite/vite/dist/dev.js")) { throw 'Vite runner missing.' }
        bun run --cwd "$project/frontend" check
        # Exercise the generated scripts from below package.json. The isolated local feed is the only
        # source of the candidate CLI, and the tool installed above is deliberately outside PATH.
        Push-Location "$project/frontend/src"
        try {
            $localVersion = (bun sharpite --version | Select-Object -Last 1) -split '\+' | Select-Object -First 1
            if ($localVersion -cne $Version) { throw "Expected Sharpite.Cli $Version, got $localVersion." }
            if ($frontend -eq 'vite') {
                bun sharpite bindings -o "$project/frontend/test/generated"
                Set-Content "$project/frontend/test/mock.mjs" @'
import assert from 'node:assert/strict';
import { mockSharpite } from '@sharpite/vite/testing';
import { greet, desktop } from './generated/bindings.js';

const host = mockSharpite({
  invoke({ name, args }) {
    if (name === 'greet') return 'Hello, ' + args[0];
    if (name === 'desktop:windows.list') return ['main', 'preview'];
    if (name === 'desktop:fs.assetUrl' && args[0] === 'photos' && args[1] === 'cat.png')
      return 'sharpite-asset://localhost/' + 'a'.repeat(32);
    throw new Error('forbidden');
  }
});
try {
  assert.equal(await greet('Ada'), 'Hello, Ada');
  assert.deepEqual(await desktop.windows.list(), ['main', 'preview']);
  assert.equal(await desktop.fs.assetUrl('photos', 'cat.png'), 'sharpite-asset://localhost/' + 'a'.repeat(32));
  await assert.rejects(desktop.fs.assetUrl('private', 'cat.png'), /forbidden/);
  const themes = [];
  const off = desktop.theme.onChanged(theme => themes.push(theme));
  host.emit('desktop:theme.changed', 'dark');
  off();
  host.emit('desktop:theme.changed', 'light');
  assert.deepEqual(themes, ['dark']);
} finally { host.dispose(); }
assert.equal('__sharpite' in globalThis, false);
console.log('PASS: installed frontend mock and generated service, window, file and event bindings');
'@
                node ../test/mock.mjs
            }
            if ($frontend -eq 'vue') {
                $checks = bun sharpite doctor | Out-String
                if ($checks -notmatch 'Examplevue.csproj frontend: Vite') { throw "Local CLI missed the Vue project. $checks" }
                bun sharpite bindings
                bun sharpite bindings --typescript -o "$project/frontend/src/generated"
                if (!(Test-Path "$project/frontend/src/generated/bindings.ts")) { throw 'Missing generated Vue client.' }
                $client = "$project/frontend/src/composables/useGreeting.ts"
                Set-Content $client (Get-Content $client -Raw).Replace('@sharpite/bindings', '../generated/bindings')
                bun run --cwd "$project/frontend" check
            }
        } finally { Pop-Location }
    }
    $aot = dotnet msbuild $project -t:CheckSharpiteRazorAot -p:PublishAot=true -p:_IsPublishing=true -nologo
    if ($aot -match 'warning SHARPITE001' -or
        [bool]($aot -match 'SHARPITE001: Razor Native AOT is in preview') -ne ($frontend -in 'razor', 'razor-interop')) {
        throw "Unexpected Razor Native AOT diagnostic for $frontend. $aot"
    }
    dotnet build $project --no-restore -p:UseSharedCompilation=false -warnaserror
    dotnet build $project --no-restore -p:UseSharedCompilation=false -warnaserror -c Release
    if ($IsWindows) {
        $session = dotnet msbuild $project -t:ComputeRunArguments -getProperty:RunArguments -nologo
        $dllSession = dotnet msbuild $project -t:ComputeRunArguments -getProperty:RunArguments -nologo -p:UseAppHost=false
        if ($session -notlike "*$appName.exe*" -or $dllSession -notlike "*$appName.dll*") {
            throw "The $frontend dev session did not honor UseAppHost."
        }
        $manifest = dotnet msbuild $project -getProperty:ApplicationManifest -nologo
        if (!$manifest -or !(Test-Path -LiteralPath $manifest -PathType Leaf)) {
            throw "Missing $frontend Windows application manifest in the installed package."
        }
        $icon = [Drawing.Icon]::ExtractAssociatedIcon("$project/bin/Debug/net11.0/$appName.exe")
        try {
            $bitmap = $icon.ToBitmap()
            try {
                $center = [int]($bitmap.Width / 2)
                if ($bitmap.GetPixel(0, 0).A -ne 0 -or
                    $bitmap.GetPixel($center, [int]($bitmap.Height / 5)).Name -ne 'ff27d1b0' -or
                    $bitmap.GetPixel($center, $center).Name -ne 'ff00866e') {
                    throw "Missing Sharpite icon in the $frontend executable."
                }
            } finally { $bitmap.Dispose() }
        } finally { $icon.Dispose() }
    }
    if ($frontend -eq 'html') {
        # Set the property before the package targets import, just as an app would.
        & $cli icons "$root/src/Sharpite.Build/sharpite.png" --output "$test/generated-icons"
        Copy-Item "$test/generated-icons/icon.ico" "$project/custom.ico"
        Set-Content "$project/Directory.Build.props" '<Project><PropertyGroup><ApplicationIcon>custom.ico</ApplicationIcon></PropertyGroup></Project>'
        $override = dotnet msbuild $project -getProperty:ApplicationIcon -nologo
        if ($override -ne 'custom.ico') {
            throw 'Sharpite replaced a user-supplied ApplicationIcon.'
        }
    }
    $rid = [Runtime.InteropServices.RuntimeInformation]::RuntimeIdentifier
    if (!(Test-Path "$project/bin/Debug/net11.0/runtimes/$rid/native/*sharpite_native.*")) { throw "Missing $rid adapter." }
    if ($frontend -eq 'html') { node "$root/web/node_modules/typescript/bin/tsc" -p "$project/frontend/jsconfig.json" }
    Write-Host "PASS: $frontend starter generated bindings and built in Debug and Release with Sharpite $Version."
}

& "$root/eng/test-doc-examples.ps1" -OutputDirectory "$test/guides"

# Resolve SDK runtime and linker packs from NuGet.org and Sharpite only from the candidate feed.
# Keep the test config outside the Razor project so the SDK won't publish it as content.
$config = (Get-Content "$root/eng/preview.config" -Raw).Replace('../artifacts/packages', $feed)
Set-Content "$test/publish.config" $config
foreach ($kind in 'html', 'razor') {
    $name = "Custom-$kind"
    $custom = "$test/$name"
    dotnet new sharpite -n $name -o $custom --no-update-check --frontend $kind --backend-dir src --frontend-dir 'web client'
    if (!(Test-Path "$custom/src/Program.cs") -or !(Test-Path "$custom/web client/index.html") -or
        (Test-Path "$custom/backend") -or (Test-Path "$custom/frontend")) { throw 'Unexpected starter layout.' }
    if ($kind -eq 'html' -and !(Select-String -Quiet -SimpleMatch 'namespace Custom_html;' "$custom/src/Greetings.cs")) {
        throw 'Invalid namespace for a hyphenated project.'
    }
    & $cli doctor --project $custom
    $publish = "$test/publish-$kind"
    if ($IsWindows) {
        $debugType = dotnet msbuild $custom -nologo -p:Configuration=Debug -getProperty:OutputType
        if ($debugType -ne 'Exe') { throw 'Expected a Debug console.' }
    }
    dotnet publish $custom -c Release -o $publish -warnaserror --configfile "$test/publish.config"
    if ($IsWindows) {
        $files = @(Get-ChildItem $publish -File -Recurse)
        if ($files.Count -ne 1 -or $files[0].Name -ne "$name.exe") { throw "Expected a single $kind EXE." }
        $pe = [System.Reflection.PortableExecutable.PEReader]::new([IO.File]::OpenRead($files[0].FullName))
        try {
            if ($pe.PEHeaders.PEHeader.Subsystem -ne 'WindowsGui') { throw 'Unexpected Release console window.' }
        } finally { $pe.Dispose() }
    }
}
if (Get-ChildItem -LiteralPath $env:NUGET_PACKAGES -Directory -Filter 'sharpite.chromium.*') {
    throw 'System starters must not download Chromium.'
}
if ($SmokeSystem) {
    pwsh -NoProfile -File "$root/eng/test-installed-completions.ps1" -Cli "$cli"
    pwsh -NoProfile -File "$root/eng/test-cli-upgrades.ps1" -Package "$packages/Sharpite.Cli.$Version.nupkg" -Artifacts "$test/cli-upgrades"
    $app = "$test/Examplehtml"
    Set-Content "$app/backend/Program.cs" @'
using System.Runtime.InteropServices;
using Sharpite;

var access = args.Contains("--hostname") ? DesktopAccess.OsInfo | DesktopAccess.HostName : DesktopAccess.OsInfo;
using var app = SharpiteApp.CreateBuilder(args)
    .MainWindow(window => window.AllowDesktop(access))
    .UseMacBiometrics(BiometricAccess.Check)
    .Expose<IBiometrics>()
    .Expose<PackageSmoke, PackageSmoke>()
    .Build();
app.Run();

public sealed class PackageSmoke(SharpiteApp app)
{
    public void Finish(string platform, string architecture, string family, string version, string? locale,
        string newLine, string extension, bool hostDenied, string? hostName, bool denied, bool biometrics)
    {
        var rid = RuntimeInformation.RuntimeIdentifier;
        var expected = Environment.GetCommandLineArgs()[^1];
        var os = platform switch { "windows" => "win", "macos" => "osx", "linux" => "linux", _ => "" };
        var hostAllowed = Environment.GetCommandLineArgs().Contains("--hostname");
        var hostOk = hostAllowed ? !hostDenied && hostName == OsInfo.GetHostName() : hostDenied && hostName is null;
        var details = family == (OperatingSystem.IsWindows() ? "windows" : "unix") &&
            version == Environment.OSVersion.Version.ToString() && (locale ?? "") == System.Globalization.CultureInfo.CurrentCulture.Name &&
            newLine == Environment.NewLine && extension == (OperatingSystem.IsWindows() ? "exe" : "");
        bool passed = rid == expected && architecture == RuntimeInformation.OSArchitecture.ToString().ToLowerInvariant() &&
            rid == $"{os}-{RuntimeInformation.ProcessArchitecture.ToString().ToLowerInvariant()}" && denied && biometrics && hostOk && details;
        Environment.ExitCode = passed ? 0 : 1;
        Console.WriteLine(passed ? $"PASS: installed Sharpite system webview package on {rid}, OS fields and hostname grant {hostAllowed}"
            : $"FAIL: expected {expected}, observed {rid}, browser received {platform}/{architecture}, grant denied: {denied}, biometric checks: {biometrics}, OS: {details}, hostname grant: {hostOk}.");
        app.Quit();
    }
}
'@
    Set-Content "$app/frontend/index.html" '<!doctype html><meta charset="utf-8"><title>Package smoke</title><script type="module" src="./verify.js"></script>'
    Set-Content "$app/frontend/verify.js" @'
import { biometrics, desktop, packageSmoke } from './sharpite/bindings.js';

const info = await desktop.os.getInfo();
const denied = await desktop.app.getInfo().then(() => false, error => error.message === 'forbidden');
const unavailable = { isAvailable: false, code: 'unavailable', kind: 'none' };
const status = await biometrics.checkStatus(false);
const valid = info.platform === 'macos'
  ? status.isAvailable === (status.code === 'ready') && ['none', 'fingerprint'].includes(status.kind) &&
      ['ready', 'unavailable', 'notEnrolled', 'lockedOut', 'passcodeNotSet'].includes(status.code)
  : Object.entries(unavailable).every(([key, value]) => status[key] === value);
const rejected = error => error.code === 'biometrics_denied';
const deniedFallback = await biometrics.checkStatus(true).then(() => false, rejected);
const deniedPrompt = await biometrics.authenticate('Test a denied request.').then(() => false, rejected);
let hostDenied = false;
const host = await desktop.os.getHostName().catch(error => {
  if (error.message !== 'forbidden') throw error;
  hostDenied = true;
  return null;
});
await packageSmoke.finish(info.platform, info.architecture, info.family, info.version, info.locale ?? null,
  info.newLine, info.executableExtension, hostDenied, host, denied, valid && deniedFallback && deniedPrompt);
'@
    . "$root/eng/smoke.ps1"
    Invoke-SharpiteSmoke dotnet @('run', '--project', $app, '--no-restore', '--', $rid)
    Invoke-SharpiteSmoke dotnet @('run', '--project', $app, '--no-build', '--', '--hostname', $rid)
    & "$root/eng/test-automation.ps1" -Project "$test/Examplevite"
    pwsh -NoProfile -File "$root/eng/test-installed-plugin.ps1" -Project "$app" -Version $Version
    pwsh -NoProfile -File "$root/eng/test-plugin-template.ps1" -Project "$app" -Version $Version -Templates "$packages/Sharpite.Templates.$Version.nupkg"
    pwsh -NoProfile -File "$root/eng/test-installed-localhost.ps1" -Project "$app" -Version $Version
    pwsh -NoProfile -File "$root/eng/test-installed-server.ps1" -Project "$app" -Version $Version
    pwsh -NoProfile -File "$root/eng/test-installed-server.ps1" -Project "$app" -Version $Version -Https
    pwsh -NoProfile -File "$root/eng/test-installed-policy.ps1" -Project "$app" -Version $Version
    pwsh -NoProfile -File "$root/eng/test-installed-isolation.ps1" -Project "$app" -Version $Version
    pwsh -NoProfile -File "$root/eng/test-installed-store.ps1" -Project "$app" -Version $Version
    pwsh -NoProfile -File "$root/eng/test-installed-build-hooks.ps1" -Project "$app" -Version $Version
    if ($SmokeWindowsX86) {
        # The .NET 11 tool installer does not create win-x86 shims. Exercise the
        # CLI's self-contained win-x86 publish separately from the NuGet tool.
        $cliX86Directory = "$test/tools-x86"
        $publishCliX86 = @('-c', 'Release', '-r', 'win-x86', '--self-contained', 'true',
            '-p:UseAppHost=true', '-p:UseSharedCompilation=false', '--configfile', "$test/NuGet.Config", '-o', $cliX86Directory)
        dotnet publish "$root/src/Sharpite.Cli/Sharpite.Cli.csproj" @publishCliX86
        $cliX86 = "$cliX86Directory/sharpite.exe"
        Move-Item -LiteralPath "$cliX86Directory/Sharpite.Cli.exe" -Destination $cliX86
        $doctor = & $cliX86 doctor --project $app
        if (!($doctor -cmatch '^Sharpite on win-x86, \.NET ')) { throw 'Expected a win-x86 CLI process.' }
        Write-Host 'PASS: self-contained CLI ran as Windows x86'
        pwsh -NoProfile -File "$root/eng/test-installed-completions.ps1" -Cli $cliX86
        dotnet publish "$app" -r win-x86 -c Release --self-contained true -o "$test/x86"
        Invoke-SharpiteSmoke "$test/x86/Examplehtml.exe" @('win-x86')
        Invoke-SharpiteSmoke "$test/x86/Examplehtml.exe" @('--hostname', 'win-x86')
        pwsh -NoProfile -File "$root/eng/test-installed-policy.ps1" -Project "$app" -Version $Version -WindowsX86
        pwsh -NoProfile -File "$root/eng/test-installed-isolation.ps1" -Project "$app" -Version $Version -WindowsX86
        pwsh -NoProfile -File "$root/eng/test-installed-plugin.ps1" -Project "$app" -Version $Version -WindowsX86
        pwsh -NoProfile -File "$root/eng/test-plugin-template.ps1" -Project "$app" -Version $Version -Templates "$packages/Sharpite.Templates.$Version.nupkg" -WindowsX86
        pwsh -NoProfile -File "$root/eng/test-installed-localhost.ps1" -Project "$app" -Version $Version -WindowsX86
        pwsh -NoProfile -File "$root/eng/test-installed-server.ps1" -Project "$app" -Version $Version -WindowsX86
        pwsh -NoProfile -File "$root/eng/test-installed-server.ps1" -Project "$app" -Version $Version -WindowsX86 -Https
        pwsh -NoProfile -File "$root/eng/test-installed-store.ps1" -Project "$app" -Version $Version -WindowsX86
    }
}
if (!$RequireChromium) { return }

foreach ($platform in 'win-x64', 'linux-x64') {
    $runtime = Get-Item -LiteralPath "$packages/Sharpite.Chromium.$platform.$Version.nupkg"
    if ($runtime.Length -ge 250000000) { throw "$platform Chromium package exceeds the NuGet size limit." }
    $archive = [IO.Compression.ZipFile]::OpenRead($runtime.FullName)
    try {
        foreach ($asset in 'LICENSE.txt', 'CREDITS.html', 'RUST-NOTICES.txt', 'locales/en-US.pak', 'icudtl.dat', 'resources.pak') {
            if (!$archive.GetEntry("tools/chromium/$asset").Length) { throw "Missing $platform Chromium file $asset." }
        }
    } finally { $archive.Dispose() }
}

foreach ($frontend in @('html', 'razor') + $viteFrontends) {
    $appName = 'Browser' + $frontend.Replace('-', '')
    dotnet new sharpite -n $appName --frontend $frontend --backend chromium --no-update-check
    $project = "$test/$appName"
    $assets = Get-Content "$project/obj/project.assets.json" -Raw | ConvertFrom-Json -AsHashtable
    $browsers = @($assets.libraries.Keys -like 'Sharpite.Chromium.*')
    if ($browsers.Count -ne 1 -or $browsers[0] -ne "Sharpite.Chromium.$rid/$Version") {
        throw "Expected only the $rid Chromium package in $frontend. Got $browsers."
    }
    if (!(Select-String -Quiet -SimpleMatch '.UseBackend(WebViewBackend.Chromium)' "$project/backend/Program.cs")) {
        throw "The $frontend starter did not enable Chromium."
    }
    if ($frontend -ne 'html') { continue }
    dotnet build $project --no-restore -warnaserror
    dotnet publish $project -c Release -o "$test/published" --no-restore -warnaserror
    $helper = if ($IsWindows) { 'sharpite_browser.exe' } else { 'sharpite_browser' }
    $installed = "$env:NUGET_PACKAGES/sharpite.chromium.$rid/$Version/tools/chromium"
    foreach ($output in "$project/bin/Debug/net11.0", "$test/published") {
        foreach ($file in Get-ChildItem -LiteralPath $installed -Recurse -File) {
            $relative = [IO.Path]::GetRelativePath($installed, $file.FullName)
            if ((Get-Item -LiteralPath "$output/chromium/$relative").Length -ne $file.Length) {
                throw "Incorrect Chromium output for $relative."
            }
        }
        if ($IsLinux) { /usr/bin/test -x "$output/chromium/$helper" }
    }
}
Write-Host "PASS: All Chromium starters select only $rid and the browser survives build and publish."
