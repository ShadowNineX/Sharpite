#Requires -Version 7.3
[CmdletBinding()]
param([switch] $Test, [switch] $Pack, [switch] $PublishTests, [switch] $CollectSmokeFailures)

$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
$env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'
$env:DOTNET_NOLOGO = '1'
$rid = [Runtime.InteropServices.RuntimeInformation]::RuntimeIdentifier

. "$PSScriptRoot/smoke.ps1"

# On additional platform runners, report independent failures together. Build
# errors and unit test failures still stop the run before the first probe.
$smokeFailures = [Collections.Generic.List[string]]::new()
function Invoke-DesktopCheck([string] $Name, [scriptblock] $Run) {
    try { & $Run }
    catch {
        if (!$CollectSmokeFailures) { throw }
        $smokeFailures.Add($Name)
        Write-Warning "$Name failed. $($_.Exception.Message)"
    }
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
        { $_ -in 'win-x64', 'win-arm64' } { & ./rust/build.ps1 -Architecture $rid.Substring(4) -BuildTests:$Test }
        { $_ -in 'linux-x64', 'linux-arm64', 'osx-x64', 'osx-arm64' } { sh rust/build.sh "artifacts/native/$rid" }
        default { throw "Unsupported desktop architecture $rid." }
    }

    dotnet build Sharpite.slnx --no-restore -m:1 -p:UseSharedCompilation=false
    if ($Test) {
        pwsh -NoProfile -File ./eng/test-doctor.ps1
        pwsh -NoProfile -File ./eng/test-icons.ps1
        if ($IsLinux -or $IsMacOS) { sh rust/test.sh unit }
        if ($IsMacOS) {
            Invoke-DesktopCheck 'macos-window-input' { sh rust/test.sh macos-input }
            Invoke-DesktopCheck 'macos-simple-fullscreen' { sh rust/test.sh macos-simple-fullscreen }
            Invoke-DesktopCheck 'macos-fullscreen-escape' { sh rust/test.sh macos-fullscreen-escape }
            Invoke-DesktopCheck 'macos-file-drag' { sh rust/test.sh macos-file-drag }
            Invoke-DesktopCheck 'macos-window-shadow-native' { sh rust/test.sh macos-window-shadow }
            Invoke-DesktopCheck 'macos-window-shadow' { pwsh -NoProfile -File ./eng/test-macos-window-shadow.ps1 }
            Invoke-DesktopCheck 'macos-traffic-lights' { sh rust/test.sh macos-traffic-lights }
            Invoke-DesktopCheck 'macos-cursor-appearance' { sh rust/test.sh macos-cursor-appearance }
            Invoke-DesktopCheck 'macos-magnification' { sh rust/test.sh macos-magnification }
            Invoke-DesktopCheck 'macos-swipe-navigation' { sh rust/test.sh macos-swipe-navigation }
            Invoke-DesktopCheck 'macos-minimum-font-size' { sh rust/test.sh macos-minimum-font-size }
            Invoke-DesktopCheck 'macos-webview-print' { sh rust/test.sh macos-webview-print }
            Invoke-DesktopCheck 'macos-window-effective-theme' { sh rust/test.sh macos-window-effective-theme }
            Invoke-DesktopCheck 'macos-window-level' { sh rust/test.sh macos-window-level }
            Invoke-DesktopCheck 'macos-transient-hide' { sh rust/test.sh macos-transient-hide }
            Invoke-DesktopCheck 'macos-cursor-grab-lifecycle' { sh rust/test.sh macos-cursor-grab-lifecycle }
            Invoke-DesktopCheck 'macos-about-metadata' { sh rust/test.sh macos-about-metadata }
            Invoke-DesktopCheck 'macos-message-buttons' { sh rust/test.sh macos-message-buttons }
            Invoke-DesktopCheck 'macos-activation-policy' { sh rust/test.sh macos-activation-policy }
            Invoke-DesktopCheck 'macos-activation-policy-prohibited' { sh rust/test.sh macos-activation-policy-prohibited }
            Invoke-DesktopCheck 'macos-native-desktop' { sh rust/test.sh desktop }
            Invoke-DesktopCheck 'macos-window-tabbing' { pwsh -NoProfile -File ./eng/test-macos-window-tabbing.ps1 }
            Invoke-DesktopCheck 'macos-title-bar' { pwsh -NoProfile -File ./eng/test-macos-title-bar.ps1 }
            Invoke-DesktopCheck 'macos-first-mouse' { pwsh -NoProfile -File ./eng/test-macos-first-mouse.ps1 }
            if ($env:GITHUB_ACTIONS -ceq 'true' -and $env:RUNNER_ENVIRONMENT -ceq 'github-hosted') {
                Invoke-DesktopCheck 'macos-cursor-position' { sh rust/test.sh macos-cursor-position }
            }
        }
        if ($IsLinux -and $env:DISPLAY) {
            sh rust/linux-fixture.sh artifacts/title-bar-x11
            timeout -k 5s 60s ./artifacts/title-bar-x11
            sh eng/test-linux-x11-hotkeys.sh
            sh eng/test-linux-portal-hotkeys.sh
            sh eng/test-linux-notifications.sh
        }
        node "$vite/node_modules/typescript/bin/tsc" -p $vite
        bun run --cwd $razorInterop check
        dotnet test --solution Sharpite.slnx --no-build
        Invoke-DesktopCheck 'desktop-app-arguments' { pwsh -NoProfile -File ./eng/test-desktop-app-arguments.ps1 -Desktop }
        Invoke-DesktopCheck 'desktop-cli-matches' { pwsh -NoProfile -File ./eng/test-desktop-app-arguments.ps1 -Desktop -Declarative }
        Invoke-DesktopCheck 'desktop-sql' { pwsh -NoProfile -File ./eng/test-desktop-sql.ps1 }
        Invoke-DesktopCheck 'owned-windows' { pwsh -NoProfile -File ./eng/test-owned-windows.ps1 }
        Invoke-DesktopCheck 'caption-buttons' { pwsh -NoProfile -File ./eng/test-caption-buttons.ps1 }
        Invoke-DesktopCheck 'desktop-paths' { pwsh -NoProfile -File ./eng/test-desktop-paths.ps1 }
        Invoke-DesktopCheck 'desktop-images' { pwsh -NoProfile -File ./eng/test-desktop-images.ps1 }
        $cursorOptions = @(if ($IsLinux -and ($env:GDK_BACKEND -eq 'wayland' -or
            (!$env:GDK_BACKEND -and $env:WAYLAND_DISPLAY -and !$env:DISPLAY))) { '-ExpectUnavailable' })
        Invoke-DesktopCheck 'cursor-position' { pwsh -NoProfile -File ./eng/test-cursor-position.ps1 @cursorOptions }
        if (!$IsLinux -or $env:WAYLAND_DISPLAY) {
            Invoke-DesktopCheck 'simple-fullscreen' { pwsh -NoProfile -File ./eng/test-fullscreen-monitor.ps1 -Simple }
        } else {
            Invoke-DesktopCheck 'display-lookup' { pwsh -NoProfile -File ./eng/test-fullscreen-monitor.ps1 -DisplayLookupOnly }
        }
        Invoke-DesktopCheck 'webview-navigation' { pwsh -NoProfile -File ./eng/test-webview-navigation.ps1 }
        Invoke-DesktopCheck 'resident-app' { pwsh -NoProfile -File ./eng/test-resident-app.ps1 }
        Invoke-DesktopCheck 'workspaces' { pwsh -NoProfile -File ./eng/test-workspaces.ps1 }
        Invoke-DesktopCheck 'static-webview' { pwsh -NoProfile -File ./eng/test-static-webview.ps1 }
        Invoke-DesktopCheck 'user-agent' { pwsh -NoProfile -File ./eng/test-user-agent.ps1 }
        Invoke-DesktopCheck 'document-title' { pwsh -NoProfile -File ./eng/test-document-title.ps1 }
        if (($IsLinux -and ($env:DISPLAY -or $env:WAYLAND_DISPLAY)) -or
            ($IsMacOS -and [OperatingSystem]::IsMacOSVersionAtLeast(14)) -or
            ($IsWindows -and $env:GITHUB_ACTIONS -ceq 'true' -and $env:RUNNER_ENVIRONMENT -ceq 'github-hosted')) {
            Invoke-DesktopCheck 'webview-clear-all' { pwsh -NoProfile -File ./eng/test-webview-clear-all.ps1 }
            Invoke-DesktopCheck 'webview-profile-cookies' { pwsh -NoProfile -File ./eng/test-webview-profile-cookies.ps1 }
            Invoke-DesktopCheck 'private-webview' { pwsh -NoProfile -File ./eng/test-private-webview.ps1 }
        }
        if ($IsLinux -and ($env:DISPLAY -or $env:WAYLAND_DISPLAY)) {
            Invoke-DesktopCheck 'webkitgtk-downloads' { pwsh -NoProfile -File ./eng/test-linux-webview-downloads.ps1 }
            Invoke-DesktopCheck 'webkitgtk-download-destinations' { pwsh -NoProfile -File ./eng/test-browser-download-destination.ps1 }
            Invoke-DesktopCheck 'linux-launcher' { bash ./eng/test-linux-launcher.sh }
        }
        if ($IsMacOS -and $env:GITHUB_ACTIONS -ceq 'true' -and $env:RUNNER_ENVIRONMENT -ceq 'github-hosted') {
            Invoke-DesktopCheck 'wkwebview-downloads' { pwsh -NoProfile -File ./eng/test-macos-webview-downloads.ps1 }
            Invoke-DesktopCheck 'macos-selected-display-fullscreen' { pwsh -NoProfile -File ./eng/test-fullscreen-monitor.ps1 }
        }
        if ($IsWindows -and $env:GITHUB_ACTIONS -ceq 'true' -and $env:RUNNER_ENVIRONMENT -ceq 'github-hosted') {
            Invoke-DesktopCheck 'webview2-inprivate' { pwsh -NoProfile -File ./eng/test-windows-inprivate.ps1 }
            Invoke-DesktopCheck 'webview2-downloads' { pwsh -NoProfile -File ./eng/test-windows-webview-downloads.ps1 }
            Invoke-DesktopCheck 'webview2-download-destinations' { pwsh -NoProfile -File ./eng/test-browser-download-destination.ps1 }
            Invoke-DesktopCheck 'webview2-file-drops' { pwsh -NoProfile -File ./eng/test-windows-webview2-file-drops.ps1 -InProcessDevTools }
            Invoke-DesktopCheck 'webview2-renderer-recovery' { pwsh -NoProfile -File ./eng/test-windows-webview2-recovery.ps1 }
            Invoke-DesktopCheck 'webview2-print-preview' { pwsh -NoProfile -File ./eng/test-windows-webview-print.ps1 -RuntimeIdentifier $rid }
            Invoke-DesktopCheck 'webview2-zoom-controls' { pwsh -NoProfile -File ./eng/test-windows-webview-zoom.ps1 }
            Invoke-DesktopCheck 'webview2-accelerators' { pwsh -NoProfile -File ./eng/test-windows-webview-accelerators.ps1 }
            Invoke-DesktopCheck 'webview2-non-client-regions' { pwsh -NoProfile -File ./eng/test-windows-webview2-non-client.ps1 -RuntimeIdentifier $rid }
            Invoke-DesktopCheck 'webview2-interaction' { pwsh -NoProfile -File ./eng/test-windows-webview-interaction.ps1 -RuntimeIdentifier $rid }
            Invoke-DesktopCheck 'webview2-background' { pwsh -NoProfile -File ./eng/test-windows-webview-background.ps1 }
            Invoke-DesktopCheck 'windows-native-owner' { pwsh -NoProfile -File ./eng/test-windows-native-owner.ps1 }
            Invoke-DesktopCheck 'windows-cooperative-owner' { pwsh -NoProfile -File ./eng/test-windows-cooperative-owner.ps1 }
            Invoke-DesktopCheck 'windows-native-child' { pwsh -NoProfile -File ./eng/test-windows-native-child.ps1 }
            Invoke-DesktopCheck 'windows-move-events' { pwsh -NoProfile -File ./eng/test-windows-move-events.ps1 -RuntimeIdentifier $rid }
            Invoke-DesktopCheck 'windows-snap-maximize-policy' { pwsh -NoProfile -File ./eng/test-snap.ps1 -VerifyPolicy -RuntimeIdentifier $rid }
            Invoke-DesktopCheck 'windows-dialog-severity' { pwsh -NoProfile -File ./eng/test-windows-dialog-severity.ps1 }
            Invoke-DesktopCheck 'windows-dialog-buttons' { pwsh -NoProfile -File ./eng/test-windows-message-buttons.ps1 -RuntimeIdentifier $rid }
            Invoke-DesktopCheck 'windows-picker-filters' { pwsh -NoProfile -File ./eng/test-windows-picker-filters.ps1 }
            Invoke-DesktopCheck 'windows-app-icon' { pwsh -NoProfile -File ./eng/test-windows-app-icon.ps1 }
            Invoke-DesktopCheck 'windows-caption-icon' { pwsh -NoProfile -File ./eng/test-windows-caption-icon.ps1 -Framework }
            Invoke-DesktopCheck 'windows-frame-palette' { pwsh -NoProfile -File ./eng/test-windows-frame-palette.ps1 -RuntimeIdentifier $rid }
            Invoke-DesktopCheck 'windows-window-shape' { pwsh -NoProfile -File ./eng/test-windows-window-shape-app.ps1 }
            Invoke-DesktopCheck 'windows-window-mask' { pwsh -NoProfile -File ./eng/test-windows-window-mask.ps1 }
            Invoke-DesktopCheck 'windows-menu-visibility' { pwsh -NoProfile -File ./eng/test-windows-menu-visibility.ps1 }
            Invoke-DesktopCheck 'windows-window-policies' { pwsh -NoProfile -File ./eng/test-windows-window-policies.ps1 }
            Invoke-DesktopCheck 'windows-notification-permissions' { pwsh -NoProfile -File ./eng/test-windows-notification-permissions.ps1 }
        }
        if (!$IsLinux -or $env:GDK_BACKEND -eq 'x11') {
            Invoke-DesktopCheck 'window-input' { pwsh -NoProfile -File ./eng/test-window-input.ps1 }
        }
        if ($env:GITHUB_ACTIONS -ceq 'true' -and $env:RUNNER_ENVIRONMENT -ceq 'github-hosted') {
            Invoke-DesktopCheck 'saved-selections' { pwsh -NoProfile -File ./eng/test-saved-selections.ps1 }
        }
        if ($IsWindows -or $IsMacOS) {
            Invoke-DesktopCheck 'window-state' { pwsh -NoProfile -File ./eng/test-window-state.ps1 }
        }
        Invoke-DesktopCheck 'websocket' { pwsh -NoProfile -File ./eng/test-websocket.ps1 -CheckIdle }
        foreach ($probe in 'activation', 'restart', 'exit', 'shell', 'http', 'opener',
            'logging', 'filesystem', 'asset-middleware', 'resource-schemes', 'positioner') {
            Invoke-DesktopCheck $probe { pwsh -NoProfile -File "./eng/test-$probe.ps1" }
            if ($probe -eq 'asset-middleware' -and ($IsWindows -or $IsLinux)) {
                Invoke-DesktopCheck 'asset-middleware-vite' { pwsh -NoProfile -File ./eng/test-asset-middleware.ps1 -ViteDevelopment }
            }
            if ($probe -eq 'resource-schemes') {
                Invoke-DesktopCheck 'resource-schemes-vite' { pwsh -NoProfile -File ./eng/test-resource-schemes.ps1 -Development }
            }
        }
        foreach ($app in 'Sharpite.Demo', 'Sharpite.ViteDemo', 'Sharpite.RazorInteropDemo', 'Sharpite.RazorDemo') {
            $options = @('run', '--project', "samples/$app", '--no-build', '--', '--smoke')
            if ($app -eq 'Sharpite.Demo') { $options += '--test-size-constraints' }
            Invoke-DesktopCheck $app { Invoke-SharpiteSmoke dotnet $options }
        }
        Invoke-DesktopCheck 'dev' {
            Invoke-SharpiteSmoke dotnet @('src/Sharpite.Cli/bin/Debug/net11.0/Sharpite.Cli.dll', 'dev', '--project',
                'samples/Sharpite.Demo', '--no-build', '--', '--smoke', '--test-dev-host', '--no-tray', '--two-windows', '--transparent', '--borderless')
        }
        if ($smokeFailures.Count) { throw "Desktop checks failed: $($smokeFailures -join ', ')" }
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
