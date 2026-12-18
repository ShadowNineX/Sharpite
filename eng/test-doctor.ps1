#Requires -Version 7.3
[CmdletBinding()]
param([string] $Cli = "$PSScriptRoot/../src/Sharpite.Cli/bin/Debug/net11.0/Sharpite.Cli.dll")

$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
$root = (Resolve-Path "$PSScriptRoot/..").Path
$Cli = (Resolve-Path $Cli).Path
$env:DOTNET_CLI_USE_MSBUILD_SERVER = '0'
$env:DOTNET_NOLOGO = '1'

function Assert-SharpiteCommand([int] $Expected, [string[]] $Arguments, [string] $Pattern, [string] $Forbidden) {
    $PSNativeCommandUseErrorActionPreference = $false
    $output = (dotnet $Cli @Arguments 2>&1 | Out-String)
    if ($LASTEXITCODE -ne $Expected -or $output -notmatch $Pattern) {
        throw "sharpite $Arguments returned $LASTEXITCODE, expected $Expected matching '$Pattern'. $output"
    }
    if ($Forbidden -and $output -match $Forbidden) { throw "sharpite $Arguments exposed a private command. $output" }
}

function Start-SharpiteCommand([string[]] $Arguments) {
    $start = [Diagnostics.ProcessStartInfo]::new('dotnet')
    $start.RedirectStandardOutput = $true
    $start.RedirectStandardError = $true
    $start.ArgumentList.Add($Cli)
    foreach ($arg in $Arguments) { $start.ArgumentList.Add($arg) }
    return [Diagnostics.Process]::Start($start)
}

function Stop-SharpiteCommand([Diagnostics.Process] $Command) {
    try {
        if (!$Command.HasExited) { $Command.Kill($true) }
        if (!$Command.WaitForExit(5000)) { throw 'The test CLI process did not stop.' }
    } finally { $Command.Dispose() }
}

function Wait-SharpiteOutput([Diagnostics.Process] $Command, [string] $Until) {
    $log = [Text.StringBuilder]::new()
    $deadline = [DateTime]::UtcNow.AddSeconds(60)
    do {
        $remaining = $deadline - [DateTime]::UtcNow
        if ($remaining.TotalSeconds -le 0) { throw "Timed out waiting for '$Until'. $log" }
        $line = $Command.StandardOutput.ReadLineAsync().WaitAsync($remaining).GetAwaiter().GetResult()
        if ($null -eq $line) { throw "Exited before '$Until'. $log" }
        [void] $log.AppendLine($line)
    } until ($line -match $Until)
    return $log.ToString()
}

$test = "$root/artifacts/doctor/$([Guid]::NewGuid().ToString('N'))/App With Spaces"
$project = "$test/Example.csproj"
New-Item -ItemType Directory -Path "$test/frontend" | Out-Null
Set-Content "$test/Directory.Build.props" '<Project />'
Set-Content "$test/Directory.Build.targets" '<Project><PropertyGroup><SharpiteFrontend>Vite</SharpiteFrontend></PropertyGroup></Project>'
Set-Content "$test/frontend/index.html" '<!doctype html><title>Doctor</title>'
Set-Content "$test/frontend/package.json" '{}'
$escapedRoot = [Security.SecurityElement]::Escape($root)
Set-Content $project @"
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <TargetFramework>net11.0</TargetFramework>
    <OutputType>Exe</OutputType>
    <SharpiteIcon>custom.ico</SharpiteIcon>
  </PropertyGroup>
  <ItemGroup>
    <Reference Include="Sharpite" HintPath="$escapedRoot/src/Sharpite/bin/Debug/net11.0/Sharpite.dll" />
  </ItemGroup>
  <Import Project="$escapedRoot/src/Sharpite.Build/Sharpite.targets" />
</Project>
"@

Push-Location $root
try {
    Assert-SharpiteCommand 0 @() 'html, vite, react, vue, svelte, razor or razor-interop' '(?m)^\s*(assets|session)\b'
    Assert-SharpiteCommand 0 @('help') 'sharpite \[command\]'
    Assert-SharpiteCommand 0 @('--version') '\d+\.\d+\.\d+'
    Assert-SharpiteCommand 0 @('dev','--help') '(?s)--project.*--configuration.*--no-build'
    Assert-SharpiteCommand 0 @('bindings','-h') '(?s)--project.*--watch'
    Assert-SharpiteCommand 0 @('doctor','--help') '--project'
    Assert-SharpiteCommand 2 @('unknown') 'invalid arguments'
    Assert-SharpiteCommand 2 @('doctor','--watch') '--watch'
    Assert-SharpiteCommand 2 @('bindings','--project') '--project'
    Assert-SharpiteCommand 2 @('dev','-c') '--configuration|-c'
    Assert-SharpiteCommand 2 @('session','missing') 'invalid arguments'
    Assert-SharpiteCommand 0 @('doctor') '\[ok\] (WebView2|WebKitGTK|WKWebView)'
    Assert-SharpiteCommand 0 @('doctor','--project','samples/Sharpite.Demo') 'frontend: Html'
    Assert-SharpiteCommand 0 @('doctor','--project','samples/Sharpite.RazorDemo') 'frontend: Razor'
    Assert-SharpiteCommand 0 @('doctor','--project','samples/Sharpite.ViteDemo') '\[ok\] @sharpite/vite/dist/dev.js'
    Assert-SharpiteCommand 1 @('doctor','--project',$project) 'bun install --cwd frontend'
    # Discovery starts at the caller, including from a nested package under a path with spaces.
    $nested = "$test/frontend/src/components"
    New-Item -ItemType Directory -Path $nested | Out-Null
    Push-Location $nested
    try {
        Assert-SharpiteCommand 1 @('doctor') 'Example.csproj frontend: Vite'
        Assert-SharpiteCommand 0 @('doctor','--project',"$root/samples/Sharpite.Demo") 'frontend: Html'
        Assert-SharpiteCommand 2 @('bindings','--project','.') 'Expected one C# project'
        Assert-SharpiteCommand 2 @('doctor','--project','.') 'Expected one C# project'
    } finally { Pop-Location }

    $inner = "$test/inner"
    New-Item -ItemType Directory -Path "$inner/sub" | Out-Null
    Set-Content "$inner/.git" 'gitdir: ../separate-git-dir'
    Push-Location "$inner/sub"
    try {
        Assert-SharpiteCommand 0 @('doctor') 'No project selected'
        Assert-SharpiteCommand 2 @('bindings') 'Expected one C# project'
        Assert-SharpiteCommand 2 @('dev') 'Expected one C# project'
        Copy-Item $project "$inner/First.csproj"
        Assert-SharpiteCommand 1 @('doctor') 'First.csproj frontend: Vite'
        Copy-Item $project "$inner/Second.csproj"
        foreach ($command in 'bindings','dev','doctor') {
            Assert-SharpiteCommand 2 @($command) 'Expected one C# project.*inner.*--project'
        }
        Assert-SharpiteCommand 1 @('doctor','--project','../Second.csproj') 'Second.csproj frontend: Vite'
    } finally { Pop-Location }
    Set-Content "$test/global.json" '{"sdk":{"version":"99.0.100","rollForward":"disable"}}'
    Assert-SharpiteCommand 1 @('doctor','--project',$project) '\[fail\] Selected SDK.*global.json'
    Copy-Item "$root/global.json" "$test/global.json"
    Assert-SharpiteCommand 2 @('doctor','--project',"$test/missing.csproj") 'Expected one C# project'
    Assert-SharpiteCommand 2 @('bindings','--not-an-option') 'invalid arguments'
    if ((dotnet msbuild $project -nologo -getProperty:ApplicationIcon) -ne 'custom.ico') {
        throw 'SharpiteIcon was not applied.'
    }
    if ((dotnet msbuild $project -nologo -getProperty:ApplicationIcon -p:ApplicationIcon=explicit.ico) -ne 'explicit.ico') {
        throw 'An explicit ApplicationIcon did not take precedence.'
    }

    $source = "$test/Exports.cs"
    $types = "$test/obj/Sharpite/types/bindings.d.ts"
    Set-Content $source 'using Sharpite; public static class Api { [JsFunction] public static string Initial() => "ok"; }'
    Push-Location $nested
    try { Assert-SharpiteCommand 0 @('bindings') 'bindings.d.ts' } finally { Pop-Location }
    if ((Get-Content $types -Raw) -notmatch '\binitial\b') { throw 'Binding generation failed before frontend install.' }
    Push-Location $nested
    try {
        Assert-SharpiteCommand 0 @('bindings', '--output', '../my client') 'Sharpite client:'
        if (!(Test-Path '../my client/bindings.js') -or !(Test-Path '../my client/bindings.d.ts') -or
            (Test-Path '../my client/Bindings.g.cs')) { throw 'Expected only the public client relative to the caller.' }
        Assert-SharpiteCommand 1 @('bindings', '--typescript', '-o', '../my client') 'Conflicting binding format'
        if (Test-Path '../my client/bindings.ts') { throw 'Mixed binding formats in one output.' }
        Set-Content '../my client/bindings.d.ts' 'user declarations'
        Assert-SharpiteCommand 1 @('bindings', '-o', '../my client') 'Refusing to overwrite'
        if ((Get-Content '../my client/bindings.d.ts' -Raw).Trim() -ne 'user declarations') {
            throw 'The generator replaced a developer-owned file.'
        }
    } finally { Pop-Location }
    $time = (Get-Item $types).LastWriteTimeUtc

    $custom = "$test/generated client/bindings.ts"
    $watch = Start-SharpiteCommand @('bindings', '--watch', '--project', $project, '-o', "$test/generated client", '--typescript')
    try {
        $errors = $watch.StandardError.ReadToEndAsync()
        [void] (Wait-SharpiteOutput $watch 'Watching binding sources')
        $original = Get-Content $custom -Raw
        if ($original -notmatch 'export const initial:') { throw 'Missing standalone TypeScript module.' }
        if ((Get-Item $types).LastWriteTimeUtc -ne $time) { throw 'Unchanged declarations were rewritten.' }
        Set-Content $source 'using Sharpite; public static class Api { [JsFunction("same")] public static int A() => 1; [JsFunction("same")] public static int B() => 2; }'
        $failure = Wait-SharpiteOutput $watch 'Watching binding sources'
        if ($failure -notmatch 'SHARPITE002.*Duplicate export.*Exports.cs') { throw "Missing binding diagnostic. $failure" }
        if ((Get-Item $types).LastWriteTimeUtc -ne $time) { throw 'Failed generation replaced valid declarations.' }
        if ((Get-Content $custom -Raw) -cne $original) { throw 'Failed generation changed the exported client.' }
        Set-Content $source 'using Sharpite; public static class Api { [JsFunction] public static string Revised() => "new"; }'
        $refresh = Wait-SharpiteOutput $watch 'Watching binding sources'
        $updated = Get-Content $types -Raw
        if ((Get-Content $custom -Raw) -notmatch 'export const revised:') { throw 'Watch did not update the exported client.' }
        if ($updated -notmatch '\brevised\b' -or $updated -match '\binitial\b') {
            throw "Watch did not recover and remove the old export. $refresh"
        }
    } finally {
        Stop-SharpiteCommand $watch
    }
    if ($errors.WaitAsync([TimeSpan]::FromSeconds(5)).GetAwaiter().GetResult() -notmatch 'Binding refresh failed') { throw 'Missing watch retry message.' }

    $failure = & {
        $PSNativeCommandUseErrorActionPreference = $false
        $output = dotnet build $project --no-restore --nologo 2>&1 | Out-String
        if ($LASTEXITCODE -eq 0) { throw 'The Vite build succeeded without its dependencies.' }
        return $output
    }
    if ($failure -notmatch 'SHARPITE003.*sharpite doctor' -or $failure -notmatch 'bun install') {
        throw "Missing frontend packaging diagnostic. $failure"
    }

    # The fixture forwards to the same dev session as a desktop app, with no GUI dependency.
    New-Item -ItemType Directory -Path "$test/Client UI" | Out-Null
    Set-Content "$test/Client UI/index.html" '<!doctype html><title>Custom layout</title>'
    $escapedCli = [Security.SecurityElement]::Escape($Cli)
    Set-Content "$test/Directory.Build.targets" @"
<Project>
  <PropertyGroup>
    <SharpiteFrontend>Html</SharpiteFrontend>
    <SharpiteFrontendDirectory>Client UI</SharpiteFrontendDirectory>
    <SharpiteBindingsDirectory>Client UI/generated</SharpiteBindingsDirectory>
    <SharpiteBindingsFormat>ts</SharpiteBindingsFormat>
    <_SpRunner>$escapedCli</_SpRunner>
    <UseSharedCompilation>false</UseSharedCompilation>
  </PropertyGroup>
</Project>
"@
    Copy-Item "$root/src/Sharpite.Build/sharpite.ico" "$test/custom.ico"
    Assert-SharpiteCommand 0 @('doctor','--project',$project) 'Client UI/index.html'
    Assert-SharpiteCommand 0 @('bindings','--project',$project) 'generated[/\\]bindings.ts'
    if (!(Test-Path "$test/Client UI/generated/bindings.ts")) { throw 'Missing configured TS client.' }
    Set-Content $source 'using Sharpite; public static class Api { [JsFunction] public static string Revised() => "waiting"; }'
    Set-Content "$test/Program.cs" @'
using System;
if (args is not ["with spaces", "--help", "--version", "--project", "app path", "--", "-c"] ||
    System.IO.Path.GetFileName(Environment.GetEnvironmentVariable("SHARPITE_DEV_ROOT")) != "Client UI") return 3;
Console.WriteLine("Ready: " + Api.Revised());
if (Api.Revised() == "waiting") await System.Threading.Tasks.Task.Delay(-1);
return 17;
'@
    dotnet build $project --no-restore --nologo
    $session = Start-SharpiteCommand @('dev', '--project', $project, '--no-build', '-c', 'Debug',
        '--', 'with spaces', '--help', '--version', '--project', 'app path', '--', '-c')
    try {
        $errors = $session.StandardError.ReadToEndAsync()
        [void] (Wait-SharpiteOutput $session 'Ready: waiting')
        Set-Content $source 'using Sharpite; public static class Api { [JsFunction] public static string Revised() => MissingName; }'
        [void] (Wait-SharpiteOutput $session 'Exports.cs.*CS0103')
        Set-Content $source 'using Sharpite; public static class Api { [JsFunction] public static string Revised() => "done"; [JsFunction] public static int Added() => 42; }'
        $recovery = Wait-SharpiteOutput $session 'Ready: done'
        if (!$session.WaitForExit(60000) -or $session.ExitCode -ne 17) { throw 'Dev session did not propagate the app exit code.' }
        if ($errors.WaitAsync([TimeSpan]::FromSeconds(5)).GetAwaiter().GetResult() -notmatch 'Build failed' -or
            $recovery -notmatch 'Updated TypeScript declarations' -or (Get-Content $types -Raw) -notmatch '\badded\b') {
            throw "Missing retry or binding diagnostics. $recovery"
        }
    } finally {
        Stop-SharpiteCommand $session
    }
    Push-Location $nested
    try {
        # Application flags after -- must never select the project or change the launch configuration.
        Assert-SharpiteCommand 17 @('dev','--no-build','-c','Debug','--','with spaces','--help','--version',
            '--project','app path','--','-c') 'Ready: done'
    } finally { Pop-Location }
    Write-Output 'Sharpite doctor, app icon, binding diagnostics, watch recovery and developer restart passed.'
} finally {
    Pop-Location
}
