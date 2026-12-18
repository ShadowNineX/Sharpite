#Requires -Version 7.3
[CmdletBinding()]
param([switch] $Test, [switch] $Pack, [switch] $PublishTests)

$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
$env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'
$env:DOTNET_NOLOGO = '1'
$rid = [Runtime.InteropServices.RuntimeInformation]::RuntimeIdentifier

function Invoke-RazorCounter([string] $File, [string[]] $Options = @()) {
    # A stalled native event loop cannot service the demo's own Quit request.
    $start = [Diagnostics.ProcessStartInfo]::new($File)
    $start.UseShellExecute = $false
    foreach ($arg in $Options + @('--smoke')) { $start.ArgumentList.Add($arg) }
    $app = [Diagnostics.Process]::Start($start)
    try {
        if (!$app.WaitForExit(60000)) {
            $app.Kill($true)
            throw 'The Razor counter process did not exit within 60 seconds.'
        }
        if ($app.ExitCode) { throw "The Razor counter exited with code $($app.ExitCode)." }
    } finally { $app.Dispose() }
}

Push-Location "$PSScriptRoot/.."
try {
    bun install --cwd web --frozen-lockfile
    if ($Test) {
        bun run --cwd web check
        bun run --cwd web test
    } else {
        bun run --cwd web build
    }
    $vite = 'samples/Sharpite.ViteDemo/frontend'
    bun install --cwd $vite --frozen-lockfile
    $razorInterop = 'samples/Sharpite.RazorInteropDemo/frontend'
    bun install --cwd $razorInterop --frozen-lockfile
    dotnet restore Sharpite.slnx -m:1
    switch ($rid) {
        'win-x64' { & ./native/windows/build.ps1 }
        'linux-x64' { sh native/linux/build.sh "artifacts/native/$rid" }
        { $_ -in 'osx-x64', 'osx-arm64' } { sh native/macos/build.sh "artifacts/native/$rid" }
        default { throw "Unsupported desktop architecture $rid." }
    }

    dotnet build Sharpite.slnx --no-restore -m:1 -p:UseSharedCompilation=false
    if ($Test) {
        pwsh -NoProfile -File ./eng/test-doctor.ps1
        if ($IsLinux -and $env:DISPLAY) {
            $gtk = (pkg-config --cflags --libs gtk+-3.0).Split(' ', [StringSplitOptions]::RemoveEmptyEntries)
            cc -std=c11 tests/native/title-bar-x11.c "-Lartifacts/native/$rid" -lsharpite_native "-Wl,-rpath,$PWD/artifacts/native/$rid" @gtk -o artifacts/title-bar-x11
            & ./artifacts/title-bar-x11
        }
        node "$vite/node_modules/typescript/bin/tsc" -p $vite
        bun run --cwd $razorInterop check
        dotnet test --solution Sharpite.slnx --no-build
        pwsh -NoProfile -File ./eng/test-activation.ps1
        foreach ($app in 'Sharpite.Demo', 'Sharpite.ViteDemo', 'Sharpite.RazorInteropDemo') {
            dotnet run --project "samples/$app" --no-build -- --smoke
        }
        Invoke-RazorCounter dotnet @('run', '--project', 'samples/Sharpite.RazorDemo', '--no-build', '--')
        dotnet src/Sharpite.Cli/bin/Debug/net11.0/Sharpite.Cli.dll dev --project samples/Sharpite.Demo --no-build -- --smoke --test-dev-host --no-tray --two-windows --transparent --borderless
    }

    if ($Pack) {
        & ./eng/pack.ps1 -NoRestore
        if ($Test) { pwsh -NoProfile -File ./eng/test-packages.ps1 }
    }

    if ($PublishTests) {
        $publish = @('-c', 'Release', '-m:1', '-p:UseSharedCompilation=false')
        dotnet publish samples/Sharpite.Demo @publish -p:SharpiteAssetMode=External -o artifacts/demo-external
        dotnet artifacts/demo-external/Sharpite.Demo.dll --smoke --no-tray
        dotnet publish samples/Sharpite.RazorDemo @publish -o artifacts/razor-managed
        Invoke-RazorCounter dotnet @('artifacts/razor-managed/Sharpite.RazorDemo.dll')
        $exe = if ($IsWindows) { '.exe' } else { '' }
        dotnet publish samples/Sharpite.Demo @publish -r $rid -p:PublishAot=true -p:JsonSerializerIsReflectionEnabledByDefault=false -o artifacts/demo-aot
        if ($IsWindows) {
            & ./eng/test-snap.ps1 -Executable ./artifacts/demo-aot/Sharpite.Demo.exe
        } else {
            & "./artifacts/demo-aot/Sharpite.Demo$exe" --smoke --no-tray
        }
        dotnet publish samples/Sharpite.ViteDemo @publish -r $rid -p:PublishAot=true -p:JsonSerializerIsReflectionEnabledByDefault=false -p:SharpiteObfuscateJavaScript=true -p:SharpiteMinifyHtmlCss=true -o artifacts/vite-aot
        & "./artifacts/vite-aot/Sharpite.ViteDemo$exe" --smoke
        foreach ($demo in 'Sharpite.RazorDemo', 'Sharpite.RazorInteropDemo') {
            $output = "artifacts/razor-aot/$demo"
            dotnet publish "samples/$demo" @publish -r $rid -p:PublishAot=true -p:JsonSerializerIsReflectionEnabledByDefault=false -o $output
            if ($demo -eq 'Sharpite.RazorDemo') {
                Invoke-RazorCounter (Resolve-Path "./$output/$demo$exe").Path
            } else {
                & "./$output/$demo$exe" --smoke
            }
        }
    }
} finally {
    Pop-Location
}
