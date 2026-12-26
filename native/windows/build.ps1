param(
    [string] $OutputDirectory,
    [ValidateSet('x86', 'x64', 'arm64')]
    [string] $Architecture = [Runtime.InteropServices.RuntimeInformation]::ProcessArchitecture.ToString().ToLowerInvariant(),
    [switch] $BuildTests
)
$ErrorActionPreference = 'Stop'
$hostArchitecture = [Runtime.InteropServices.RuntimeInformation]::ProcessArchitecture.ToString().ToLowerInvariant()
if ($hostArchitecture -notin 'x64', 'arm64') { throw 'Run this script with x64 or ARM64 PowerShell.' }
if (!$OutputDirectory) { $OutputDirectory = Join-Path $PSScriptRoot "../../artifacts/native/win-$Architecture" }
$OutputDirectory = [System.IO.Path]::GetFullPath($OutputDirectory)
$cache = if ($env:NUGET_PACKAGES) { $env:NUGET_PACKAGES } else { Join-Path $HOME '.nuget/packages' }
$package = Join-Path $cache 'microsoft.web.webview2/1.0.3719.77/build/native'
if (-not (Test-Path (Join-Path $package 'include/WebView2.h'))) { throw 'WebView2 1.0.3719.77 is required in the NuGet package cache.' }
$loader = Join-Path $package "$Architecture/WebView2LoaderStatic.lib"
if (!(Test-Path -LiteralPath $loader -PathType Leaf)) { throw "The WebView2 package is missing its $Architecture static loader." }
$vswhere = Join-Path ${env:ProgramFiles(x86)} 'Microsoft Visual Studio/Installer/vswhere.exe'
$component = if ($Architecture -eq 'arm64') { 'Microsoft.VisualStudio.Component.VC.Tools.ARM64' }
    else { 'Microsoft.VisualStudio.Component.VC.Tools.x86.x64' }
$vs = & $vswhere -latest -products '*' -requires $component -property installationPath
if (-not $vs) { throw "Visual Studio C++ build tools for $Architecture were not found. Install $component." }
New-Item -ItemType Directory -Force $OutputDirectory | Out-Null
$devcmd = Join-Path $vs 'Common7/Tools/VsDevCmd.bat'
$source = Join-Path $PSScriptRoot 'webview2.cpp'
$include = Join-Path $package 'include'
$output = Join-Path $OutputDirectory 'sharpite_native.dll'
$sdkRoot = Join-Path ${env:ProgramFiles(x86)} 'Windows Kits/10'
$cppwinrt = Get-ChildItem "$sdkRoot/bin/10.*/$hostArchitecture/cppwinrt.exe" |
    Sort-Object { [Version]$_.Directory.Parent.Name } -Descending | Select-Object -First 1
if (!$cppwinrt) { throw 'Install the Windows 11 SDK with C++/WinRT tools.' }
$winUI = Join-Path $cache 'microsoft.windowsappsdk.winui/2.7.2'
$interactive = Join-Path $cache 'microsoft.windowsappsdk.interactiveexperiences/2.7.2'
$foundation = Join-Path $cache 'microsoft.windowsappsdk.foundation/2.7.2'
$projection = [IO.Path]::GetFullPath("$PSScriptRoot/../../artifacts/winui-headers/$Architecture")
& $cppwinrt.FullName -input "$winUI/metadata" "$interactive/metadata/10.0.18362.0" "$foundation/metadata" `
    "$package/../../lib/Microsoft.Web.WebView2.Core.winmd" "$sdkRoot/UnionMetadata/$($cppwinrt.Directory.Parent.Name)/Windows.winmd" -output $projection
if ($LASTEXITCODE) { throw "C++/WinRT header generation failed ($LASTEXITCODE)." }
$tray = 'cl /nologo /std:c++20 /EHsc /MT /bigobj /c /I"{0}" /I"{1}/include" /I"{2}/include" /I"{3}/include" "{4}/winui_tray.cpp" /Fo"{5}\winui_tray.obj"' -f $projection, $interactive, $winUI, $foundation, $PSScriptRoot, $OutputDirectory
$command = 'call "{0}" -arch={8} -host_arch={9} >nul && {7} && cl /nologo /std:c++17 /EHsc /LD /W4 /I"{1}" /I"{2}" "{3}" /Fo"{4}\sharpite_native.obj" /link /MACHINE:{10} /OUT:"{5}" /IMPLIB:"{4}\sharpite_native.lib" /PDB:"{4}\sharpite_native.pdb" "{6}" "{4}\winui_tray.obj" windowsapp.lib runtimeobject.lib ole32.lib user32.lib shell32.lib shlwapi.lib version.lib advapi32.lib' -f $devcmd, $include, (Join-Path $PSScriptRoot '../include'), $source, $OutputDirectory, $output, $loader, $tray, $Architecture, $hostArchitecture, $Architecture.ToUpperInvariant()
& cmd.exe /d /s /c $command
if ($LASTEXITCODE -ne 0) { throw "Native build failed ($LASTEXITCODE)." }
$updateHost = 'call "{0}" -arch={1} -host_arch={2} >nul && cl /nologo /std:c++17 /EHsc /MT /W4 "{3}/update_host.cpp" /Fo"{4}\update_host.obj" /link /SUBSYSTEM:WINDOWS /ENTRY:wmainCRTStartup /MACHINE:{5} /OUT:"{4}\sharpite_update.exe" bcrypt.lib shell32.lib ole32.lib advapi32.lib' -f $devcmd, $Architecture, $hostArchitecture, $PSScriptRoot, $OutputDirectory, $Architecture.ToUpperInvariant()
& cmd.exe /d /s /c $updateHost
if ($LASTEXITCODE -ne 0) { throw "Windows update helper build failed ($LASTEXITCODE)." }
$msiWebView2 = 'call "{0}" -arch={1} -host_arch={2} >nul && cl /nologo /std:c++17 /EHsc /MT /LD /W4 "{3}/msi_webview2.cpp" /Fo"{4}\msi_webview2.obj" /link /MACHINE:{5} /OUT:"{4}\sharpite_msi_webview2.dll" /IMPLIB:"{4}\sharpite_msi_webview2.lib" msi.lib advapi32.lib' -f $devcmd, $Architecture, $hostArchitecture, $PSScriptRoot, $OutputDirectory, $Architecture.ToUpperInvariant()
& cmd.exe /d /s /c $msiWebView2
if ($LASTEXITCODE -ne 0) { throw "MSI WebView2 version checker build failed ($LASTEXITCODE)." }
foreach ($file in 'LICENSE.txt', 'NOTICE.txt') {
    Copy-Item -LiteralPath (Join-Path $package "../../$file") -Destination $OutputDirectory -Force
}
if ($BuildTests) {
    $tests = [IO.Path]::GetFullPath("$PSScriptRoot/../../artifacts/native-tests/win-$Architecture")
    $fixture = [IO.Path]::GetFullPath("$PSScriptRoot/../../tests/native/tray-shell.cpp")
    New-Item -ItemType Directory -Force $tests | Out-Null
    $probe = 'call "{0}" -arch={1} -host_arch={2} >nul && cl /nologo /std:c++17 /EHsc /MT /W4 "{3}" /Fo"{4}\tray-shell.obj" /link /MACHINE:{5} /OUT:"{4}\tray-shell.exe" user32.lib shell32.lib' -f $devcmd, $Architecture, $hostArchitecture, $fixture, $tests, $Architecture.ToUpperInvariant()
    & cmd.exe /d /s /c $probe
    if ($LASTEXITCODE -ne 0) { throw "Windows shell availability probe build failed ($LASTEXITCODE)." }
    if ($Architecture -eq 'x86') {
        $abiFixture = [IO.Path]::GetFullPath("$PSScriptRoot/../../tests/native/windows-x86-abi.cpp")
        $abiProbe = 'call "{0}" -arch=x86 -host_arch={1} >nul && cl /nologo /std:c++17 /EHsc /MT /W4 "{2}" /Fo"{3}\windows-x86-abi.obj" /link /MACHINE:X86 /OUT:"{3}\windows-x86-abi.exe"' -f $devcmd, $hostArchitecture, $abiFixture, $tests
        & cmd.exe /d /s /c $abiProbe
        if ($LASTEXITCODE -ne 0) { throw "Windows x86 ABI probe build failed ($LASTEXITCODE)." }
    }
}
