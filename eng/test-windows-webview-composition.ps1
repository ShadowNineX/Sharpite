#Requires -Version 7.3
param([switch] $WithLocalProfile, [switch] $PngMask, [string] $ArtifactsPath = $env:CODEX_BUILD_OUT)

$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
if (!$IsWindows -or [Runtime.InteropServices.RuntimeInformation]::ProcessArchitecture -ne 'X64') {
    throw 'The WebView2 composition probe requires an x64 Windows host.'
}
if (!$WithLocalProfile -and ($env:GITHUB_ACTIONS -cne 'true' -or $env:RUNNER_ENVIRONMENT -cne 'github-hosted')) {
    throw 'Pass -WithLocalProfile to test only the fixture window on this desktop.'
}
. "$PSScriptRoot/smoke.ps1"
$root = Split-Path $PSScriptRoot -Parent
if (!$ArtifactsPath) { $ArtifactsPath = Join-Path $root 'artifacts' }
$probe = Join-Path $ArtifactsPath "webview-composition-$([Guid]::NewGuid().ToString('N'))"
New-Item -ItemType Directory -Path "$probe/profile" | Out-Null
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
    Invoke-SharpiteSmoke $exe @("$probe/profile") -TimeoutSeconds 75
} finally { Pop-Location }
