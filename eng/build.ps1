#Requires -Version 7.3
[CmdletBinding()]
param([switch] $Test, [switch] $Pack, [switch] $PublishTests)

$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
$env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'
$env:DOTNET_NOLOGO = '1'
$rid = [Runtime.InteropServices.RuntimeInformation]::RuntimeIdentifier

. "$PSScriptRoot/smoke.ps1"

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
        { $_ -in 'win-x64', 'win-arm64' } { & ./native/windows/build.ps1 -Architecture $rid.Substring(4) -BuildTests:$Test }
        { $_ -in 'linux-x64', 'linux-arm64' } { sh native/linux/build.sh "artifacts/native/$rid" }
        { $_ -in 'osx-x64', 'osx-arm64' } { sh native/macos/build.sh "artifacts/native/$rid" }
        default { throw "Unsupported desktop architecture $rid." }
    }

    dotnet build Sharpite.slnx --no-restore -m:1 -p:UseSharedCompilation=false
    if ($Test) {
        pwsh -NoProfile -File ./eng/test-doctor.ps1
        if ($IsLinux -and $env:DISPLAY) {
            $gtk = (pkg-config --cflags --libs gtk+-3.0).Split(' ', [StringSplitOptions]::RemoveEmptyEntries)
            cc -std=c11 tests/native/title-bar-x11.c "-Lartifacts/native/$rid" -lsharpite_native "-Wl,-rpath,$PWD/artifacts/native/$rid" @gtk -o artifacts/title-bar-x11
            timeout -k 5s 60s ./artifacts/title-bar-x11
        }
        node "$vite/node_modules/typescript/bin/tsc" -p $vite
        bun run --cwd $razorInterop check
        dotnet test --solution Sharpite.slnx --no-build
        pwsh -NoProfile -File ./eng/test-activation.ps1
        pwsh -NoProfile -File ./eng/test-restart.ps1
        pwsh -NoProfile -File ./eng/test-exit.ps1
        pwsh -NoProfile -File ./eng/test-shell.ps1
        pwsh -NoProfile -File ./eng/test-http.ps1
        pwsh -NoProfile -File ./eng/test-websocket.ps1
        pwsh -NoProfile -File ./eng/test-opener.ps1
        pwsh -NoProfile -File ./eng/test-logging.ps1
        pwsh -NoProfile -File ./eng/test-filesystem.ps1
        pwsh -NoProfile -File ./eng/test-asset-middleware.ps1
        if ($IsWindows -or $IsLinux) { pwsh -NoProfile -File ./eng/test-asset-middleware.ps1 -ViteDevelopment }
        pwsh -NoProfile -File ./eng/test-resource-schemes.ps1
        pwsh -NoProfile -File ./eng/test-positioner.ps1
        foreach ($app in 'Sharpite.Demo', 'Sharpite.ViteDemo', 'Sharpite.RazorInteropDemo', 'Sharpite.RazorDemo') {
            $options = @('run', '--project', "samples/$app", '--no-build', '--', '--smoke')
            if ($app -eq 'Sharpite.Demo') { $options += '--test-size-constraints' }
            Invoke-SharpiteSmoke dotnet $options
        }
        Invoke-SharpiteSmoke dotnet @('src/Sharpite.Cli/bin/Debug/net11.0/Sharpite.Cli.dll', 'dev', '--project',
            'samples/Sharpite.Demo', '--no-build', '--', '--smoke', '--test-dev-host', '--no-tray', '--two-windows', '--transparent', '--borderless')
    }

    if ($Pack) {
        & ./eng/pack.ps1 -NoRestore
        if ($Test) { pwsh -NoProfile -File ./eng/test-packages.ps1 }
    }

    if ($PublishTests) {
        $publish = @('-c', 'Release', '-m:1', '-p:UseSharedCompilation=false')
        dotnet publish samples/Sharpite.Demo @publish -p:SharpiteAssetMode=External -o artifacts/demo-external
        Invoke-SharpiteSmoke dotnet @('artifacts/demo-external/Sharpite.Demo.dll', '--smoke', '--no-tray')
        dotnet publish samples/Sharpite.RazorDemo @publish -o artifacts/razor-managed
        Invoke-SharpiteSmoke dotnet @('artifacts/razor-managed/Sharpite.RazorDemo.dll', '--smoke')
        $exe = if ($IsWindows) { '.exe' } else { '' }
        dotnet publish samples/Sharpite.Demo @publish -r $rid -p:PublishAot=true -p:JsonSerializerIsReflectionEnabledByDefault=false -o artifacts/demo-aot
        if ($IsWindows) {
            & ./eng/test-snap.ps1 -Executable ./artifacts/demo-aot/Sharpite.Demo.exe
        } else {
            Invoke-SharpiteSmoke "$PWD/artifacts/demo-aot/Sharpite.Demo$exe" @('--smoke', '--no-tray')
        }
        dotnet publish samples/Sharpite.ViteDemo @publish -r $rid -p:PublishAot=true -p:JsonSerializerIsReflectionEnabledByDefault=false -p:SharpiteObfuscateJavaScript=true -p:SharpiteMinifyHtmlCss=true -o artifacts/vite-aot
        Invoke-SharpiteSmoke "$PWD/artifacts/vite-aot/Sharpite.ViteDemo$exe" @('--smoke')
        foreach ($demo in 'Sharpite.RazorDemo', 'Sharpite.RazorInteropDemo') {
            $output = "artifacts/razor-aot/$demo"
            dotnet publish "samples/$demo" @publish -r $rid -p:PublishAot=true -p:JsonSerializerIsReflectionEnabledByDefault=false -o $output
            Invoke-SharpiteSmoke "$PWD/$output/$demo$exe" @('--smoke')
        }
    }
} finally {
    Pop-Location
}
