param([string]$OutputDirectory = (Join-Path $PSScriptRoot '../../artifacts/native/win-x64'))
$ErrorActionPreference = 'Stop'
$OutputDirectory = [System.IO.Path]::GetFullPath($OutputDirectory)
$cache = if ($env:NUGET_PACKAGES) { $env:NUGET_PACKAGES } else { Join-Path $HOME '.nuget/packages' }
$package = Join-Path $cache 'microsoft.web.webview2/1.0.3719.77/build/native'
if (-not (Test-Path (Join-Path $package 'include/WebView2.h'))) { throw 'WebView2 1.0.3719.77 is required in the NuGet package cache.' }
$vswhere = Join-Path ${env:ProgramFiles(x86)} 'Microsoft Visual Studio/Installer/vswhere.exe'
$vs = & $vswhere -latest -products '*' -requires Microsoft.VisualStudio.Component.VC.Tools.x86.x64 -property installationPath
if (-not $vs) { throw 'Visual Studio C++ build tools were not found.' }
New-Item -ItemType Directory -Force $OutputDirectory | Out-Null
$devcmd = Join-Path $vs 'Common7/Tools/VsDevCmd.bat'
$source = Join-Path $PSScriptRoot 'sharpite_native.cpp'
$include = Join-Path $package 'include'
$loader = Join-Path $package 'x64/WebView2LoaderStatic.lib'
$output = Join-Path $OutputDirectory 'sharpite_native.dll'
$command = 'call "{0}" -arch=x64 -host_arch=x64 >nul && cl /nologo /std:c++17 /EHsc /LD /W4 /I"{1}" /I"{2}" "{3}" /Fo"{4}\sharpite_native.obj" /link /OUT:"{5}" /IMPLIB:"{4}\sharpite_native.lib" /PDB:"{4}\sharpite_native.pdb" "{6}" ole32.lib user32.lib shell32.lib shcore.lib shlwapi.lib version.lib advapi32.lib comdlg32.lib dwmapi.lib gdi32.lib' -f $devcmd, $include, (Join-Path $PSScriptRoot '../include'), $source, $OutputDirectory, $output, $loader
& cmd.exe /d /s /c $command
if ($LASTEXITCODE -ne 0) { throw "Native build failed ($LASTEXITCODE)." }
foreach ($file in 'LICENSE.txt', 'NOTICE.txt') {
    Copy-Item -LiteralPath (Join-Path $package "../../$file") -Destination $OutputDirectory -Force
}
