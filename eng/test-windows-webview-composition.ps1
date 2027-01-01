#Requires -Version 7.3
param([switch] $WithLocalProfile, [switch] $PngMask, [string] $ArtifactsPath = $env:CODEX_BUILD_OUT,
    [switch] $DisplayCapture)

$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
if (!$IsWindows -or [Runtime.InteropServices.RuntimeInformation]::ProcessArchitecture -ne 'X64') {
    throw 'The WebView2 composition probe requires an x64 Windows host.'
}
if (!$WithLocalProfile -and ($env:GITHUB_ACTIONS -cne 'true' -or $env:RUNNER_ENVIRONMENT -cne 'github-hosted')) {
    throw 'Pass -WithLocalProfile to test only the fixture window on this desktop.'
}
if ($DisplayCapture -and $PngMask) { throw 'Choose one composition probe mode.' }
. "$PSScriptRoot/smoke.ps1"
$root = Split-Path $PSScriptRoot -Parent
if (!$ArtifactsPath) { $ArtifactsPath = Join-Path $root 'artifacts' }
$probe = Join-Path $ArtifactsPath "webview-composition-$([Guid]::NewGuid().ToString('N'))"
New-Item -ItemType Directory -Path "$probe/profile" | Out-Null
$launch = @("$probe/profile")
if ($DisplayCapture) {
    $assets = New-Item -ItemType Directory -Path "$probe/assets"
    $launch += $assets.FullName
    Set-Content -LiteralPath "$assets/index.html" -Value @'
<!doctype html>
<meta charset="utf-8">
<title>Owned WebView2 capture denial</title>
<style>
    body { margin: 0; }
    button, iframe { position: fixed; width: 100%; border: 0; }
    button { top: 0; height: 50%; }
    iframe { top: 50%; height: 50%; }
</style>
<button type="button">Request capture in the owned fixture</button>
<script>
    const child = location.search === '?child';
    const button = document.querySelector('button');
    button.addEventListener('pointermove', event => { window.captureHover = event.isTrusted; });
    window.captureReady = window.isSecureContext && typeof navigator.mediaDevices?.getDisplayMedia === 'function';
    if (child) {
        button.style.height = '100%';
    } else {
        const frame = document.createElement('iframe');
        frame.name = 'display-capture-child';
        frame.allow = 'display-capture';
        frame.src = 'index.html?child';
        document.body.append(frame);
        window.captureReports = [];
        window.captureClicks = [];
        addEventListener('message', event => {
            if (event.origin !== location.origin || (event.source !== window && event.source !== frame.contentWindow)) return;
            if (event.data.stage === 'click') window.captureClicks.push(event.data);
            else window.captureReports.push(event.data);
        });
    }
    button.addEventListener('click', async event => {
        const click = { stage: 'click', child, trusted: event.isTrusted, active: navigator.userActivation.isActive,
            focused: document.hasFocus() };
        parent.postMessage(click, location.origin);
        if (!click.trusted || !click.active) return;
        const report = { child, secure: window.isSecureContext };
        try {
            const stream = await navigator.mediaDevices.getDisplayMedia({ video: true, audio: false });
            stream.getTracks().forEach(track => track.stop());
            report.result = 'unexpected-stream';
        } catch (error) {
            report.result = error.name;
        }
        parent.postMessage(report, location.origin);
    });
</script>
'@
}
$vswhere = Join-Path ${env:ProgramFiles(x86)} 'Microsoft Visual Studio/Installer/vswhere.exe'
$install = & $vswhere -latest -products '*' -requires Microsoft.VisualStudio.Component.VC.Tools.x86.x64 -property installationPath
if (!$install) { throw 'A Visual Studio C++ x64 toolchain is required.' }
& "$install/Common7/Tools/Launch-VsDevShell.ps1" -Arch amd64 -HostArch amd64 -SkipAutomaticLocation | Out-Null
if (!$env:WindowsSdkDir) {
    # Standalone SDK installations may not be discovered by the VS developer shell.
    $kits = Join-Path ${env:ProgramFiles(x86)} 'Windows Kits/10'
    $kit = Get-ChildItem -LiteralPath "$kits/Include" -Directory | Where-Object {
        (Test-Path -LiteralPath "$($_.FullName)/um/Windows.h") -and
        (Test-Path -LiteralPath "$kits/Lib/$($_.Name)/um/x64/dcomp.lib")
    } | Sort-Object { [Version]$_.Name } -Descending | Select-Object -First 1
    if (!$kit) { throw 'A Windows SDK with DirectComposition x64 libraries is required.' }
    $kitInclude = $kit.FullName
    $env:INCLUDE += ";$($kit.FullName)/ucrt;$($kit.FullName)/shared;$($kit.FullName)/um;$($kit.FullName)/winrt"
    $env:LIB += ";$kits/Lib/$($kit.Name)/ucrt/x64;$kits/Lib/$($kit.Name)/um/x64"
} else {
    $kitInclude = Join-Path $env:WindowsSdkDir "Include/$($env:WindowsSDKVersion)"
}
$project = [xml](Get-Content -LiteralPath "$root/src/Sharpite/Sharpite.csproj" -Raw)
$version = $project.SelectSingleNode("//PackageDownload[@Include='Microsoft.Web.WebView2']").Version.Trim('[', ']')
$packages = if ($env:NUGET_PACKAGES) { $env:NUGET_PACKAGES } else { Join-Path $env:USERPROFILE '.nuget/packages' }
$sdk = (Resolve-Path -LiteralPath "$packages/microsoft.web.webview2/$version/build/native").Path
$exe = "$probe/WebViewCompositionProbe.exe"
$options = @()
$libraries = @()
if ($PngMask) {
    if (!(Test-Path -LiteralPath "$kitInclude/cppwinrt/winrt/Windows.UI.Composition.h")) {
        throw 'The PNG mask mode needs a Windows SDK with C++/WinRT Composition headers.'
    }
    $env:INCLUDE += ";$kitInclude/cppwinrt"
    $options = @('/DSHARPITE_PNG_MASK', '/bigobj')
    $libraries = @('windowsapp.lib', 'coremessaging.lib', 'windowscodecs.lib', 'd3d11.lib', 'd2d1.lib', 'comctl32.lib')
}
Push-Location -LiteralPath $probe
try {
    cl.exe /nologo /std:c++20 /EHsc /W4 /WX /MT /DUNICODE /D_UNICODE @options "/I$sdk/include" "/Fe:$exe" `
        "$PSScriptRoot/windows-webview-composition-probe.cpp" "$sdk/x64/WebView2LoaderStatic.lib" `
        /link dcomp.lib user32.lib gdi32.lib ole32.lib advapi32.lib shlwapi.lib version.lib @libraries
    Invoke-SharpiteSmoke $exe $launch -TimeoutSeconds 75
} finally { Pop-Location }
