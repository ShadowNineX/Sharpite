#Requires -Version 7.3
# Use the 64-bit SDK and Visual Studio tools to build a 32-bit process. Run after eng/build.ps1.
$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
if (!$IsWindows -or [Runtime.InteropServices.RuntimeInformation]::ProcessArchitecture -ne 'X64') {
    throw 'Run this probe on x64 Windows with 64-bit PowerShell.'
}
Push-Location "$PSScriptRoot/.."
try {
    . ./eng/smoke.ps1
    ./rust/build.ps1 -Architecture x86 -BuildTests
    ./artifacts/native-tests/win-x86/windows-x86-abi.exe (Resolve-Path artifacts/native/win-x86/sharpite_native.dll).Path `
        (Resolve-Path artifacts/native/win-x86/sharpite_msi_webview2.dll).Path
    $publish = @('-c', 'Release', '-r', 'win-x86', '--self-contained', 'true', '-p:UseSharedCompilation=false')
    dotnet publish tests/Sharpite.Tests @publish -o artifacts/tests-x86
    ./artifacts/tests-x86/Sharpite.Tests.exe
    dotnet publish samples/Sharpite.Demo @publish -o artifacts/demo-x86
    Invoke-SharpiteSmoke './artifacts/demo-x86/Sharpite.Demo.exe' @('--smoke', '--no-tray')
    $http = ./eng/test-http.ps1 -BuildOnly -RuntimeIdentifier win-x86 | Select-Object -Last 1
    Invoke-SharpiteSmoke "$http/HttpProbe.exe" @() -TimeoutSeconds 125
    ./eng/test-webview-navigation.ps1 -RuntimeIdentifier win-x86
    ./eng/test-caption-buttons.ps1 -RuntimeIdentifier win-x86
    ./eng/test-cursor-position.ps1 -RuntimeIdentifier win-x86
    ./eng/test-desktop-paths.ps1 -RuntimeIdentifier win-x86
    ./eng/test-desktop-images.ps1 -RuntimeIdentifier win-x86
    ./eng/test-logging.ps1 -RuntimeIdentifier win-x86
    ./eng/test-desktop-app-arguments.ps1 -Desktop -RuntimeIdentifier win-x86
    ./eng/test-desktop-app-arguments.ps1 -Desktop -Declarative -RuntimeIdentifier win-x86
    ./eng/test-static-webview.ps1 -RuntimeIdentifier win-x86
    ./eng/test-user-agent.ps1 -RuntimeIdentifier win-x86
    ./eng/test-document-title.ps1 -RuntimeIdentifier win-x86
    ./eng/test-webview-clear-all.ps1 -RuntimeIdentifier win-x86
    ./eng/test-fullscreen-monitor.ps1 -Simple -RuntimeIdentifier win-x86
    ./eng/test-resident-app.ps1 -RuntimeIdentifier win-x86
    ./eng/test-exit.ps1 -RuntimeIdentifier win-x86
    ./eng/test-restart.ps1 -RuntimeIdentifier win-x86
    if ($env:GITHUB_ACTIONS -ceq 'true' -and $env:RUNNER_ENVIRONMENT -ceq 'github-hosted') {
        ./eng/test-webview-profile-cookies.ps1 -RuntimeIdentifier win-x86
        ./eng/test-windows-inprivate.ps1 -RuntimeIdentifier win-x86
        ./eng/test-windows-webview-downloads.ps1 -RuntimeIdentifier win-x86
        ./eng/test-windows-webview2-file-drops.ps1 -RuntimeIdentifier win-x86 -InProcessDevTools
        ./eng/test-windows-webview2-recovery.ps1 -RuntimeIdentifier win-x86
        ./eng/test-windows-webview-print.ps1 -RuntimeIdentifier win-x86
        ./eng/test-windows-webview-zoom.ps1 -RuntimeIdentifier win-x86
        ./eng/test-windows-webview-accelerators.ps1 -RuntimeIdentifier win-x86
        ./eng/test-windows-webview-background.ps1 -RuntimeIdentifier win-x86
        ./eng/test-windows-native-owner.ps1 -RuntimeIdentifier win-x86
        ./eng/test-windows-cooperative-owner.ps1 -RuntimeIdentifier win-x86
        ./eng/test-windows-native-child.ps1 -RuntimeIdentifier win-x86
        ./eng/test-windows-window-mask.ps1 -RuntimeIdentifier win-x86
        ./eng/test-windows-dialog-severity.ps1 -RuntimeIdentifier win-x86
        ./eng/test-windows-picker-filters.ps1 -RuntimeIdentifier win-x86
        ./eng/test-windows-window-policies.ps1 -RuntimeIdentifier win-x86
        $clipboard = ./eng/test-clipboard.ps1 -RuntimeIdentifier win-x86 | Select-Object -Last 1
        Invoke-SharpiteSmoke $clipboard @('--disposable-clipboard', '--expect-rid=win-x86')
    }
    ./eng/test-resource-schemes.ps1 -RuntimeIdentifier win-x86
} finally {
    Pop-Location
}
