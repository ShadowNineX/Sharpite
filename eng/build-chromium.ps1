$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot -Parent
$build = Join-Path $root 'artifacts/cef/build-msvc-x64'
$output = Join-Path $root 'artifacts/chromium/win-x64'
$source = Join-Path $root 'native/chromium'
$vswhere = Join-Path ${env:ProgramFiles(x86)} 'Microsoft Visual Studio/Installer/vswhere.exe'
$vs = & $vswhere -latest -products '*' -requires Microsoft.VisualStudio.Component.VC.Tools.x86.x64 -property installationPath
if (!$vs) { throw 'Install Visual Studio C++ x64 build tools with CMake and Ninja.' }

# The VS developer environment also exposes its bundled CMake and Ninja.
$devcmd = Join-Path $vs 'Common7/Tools/VsDevCmd.bat'
$configure = 'cmake -S "{0}" -B "{1}" -G Ninja -DCMAKE_BUILD_TYPE=Release -DCMAKE_TRY_COMPILE_CONFIGURATION=Release -DCEF_DEBUG_INFO_FLAG=/Z7' -f $source, $build
$jobs = if ($env:CMAKE_BUILD_PARALLEL_LEVEL) { [int]$env:CMAKE_BUILD_PARALLEL_LEVEL } else { 8 }
$compile = 'cmake --build "{0}" --parallel {1}' -f $build, $jobs
$install = 'cmake --install "{0}" --prefix "{1}"' -f $build, $output
& cmd.exe /d /s /c ('call "{0}" -arch=x64 -host_arch=x64 >nul && {1} && {2} && {3}' -f $devcmd, $configure, $compile, $install)
if ($LASTEXITCODE -ne 0) { throw "Chromium build failed ($LASTEXITCODE)." }
