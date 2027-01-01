#Requires -Version 7.3
param(
    [ValidateSet('win-x64', 'win-x86', 'win-arm64')] [string] $RuntimeIdentifier,
    [string] $NativeDll,
    [string] $ArtifactsPath = $env:CODEX_BUILD_OUT
)
$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
if (!$IsWindows) { throw 'Run this probe on Windows with WebView2.' }
$root = Split-Path $PSScriptRoot -Parent
$rid = if ($RuntimeIdentifier) { $RuntimeIdentifier } else { [Runtime.InteropServices.RuntimeInformation]::RuntimeIdentifier }
if (!$ArtifactsPath) { $ArtifactsPath = Join-Path $root 'artifacts' }
$probe = Join-Path ([IO.Path]::GetFullPath($ArtifactsPath)) ('webview2-recovery-' + [Guid]::NewGuid().ToString('N'))
$profile = Join-Path $probe 'profile'
$ready = Join-Path $probe 'managed-ready'
$output = Join-Path $probe 'published'
New-Item -ItemType Directory -Path $profile | Out-Null
dotnet publish (Join-Path $root 'tests/Fixtures/RendererRecoveryProbe/RendererRecoveryProbe.csproj') `
    -c Release -r $rid --self-contained true -o $output --artifacts-path "$probe/build" -m:1 -p:UseSharedCompilation=false -v:q
if ($NativeDll) { Copy-Item -LiteralPath $NativeDll -Destination (Join-Path $output 'sharpite_native.dll') -Force }

$start = [Diagnostics.ProcessStartInfo]::new((Join-Path $output 'RendererRecoveryProbe.exe'))
$start.WorkingDirectory = $probe
$start.UseShellExecute = $false
$start.RedirectStandardOutput = $true
$start.RedirectStandardError = $true
foreach ($key in @($start.Environment.Keys | Where-Object { $_ -like 'WEBVIEW2_*' })) {
    [void] $start.Environment.Remove($key)
}
$start.Environment['SHARPITE_TEST_PRIVATE_DISPLAY'] = '1'
$start.Environment['WEBVIEW2_USER_DATA_FOLDER'] = $profile
$start.Environment['WEBVIEW2_ADDITIONAL_BROWSER_ARGUMENTS'] = '--disable-background-networking --disable-component-update --disable-features=SpareRendererForSitePerProcess'
$start.ArgumentList.Add($rid)
$start.ArgumentList.Add($ready)
# The runtime can put its Chromium data one level below the requested folder.
$profilePath = [regex]::Escape($profile) + '(?:\\EBWebView)?'
$profileFlag = '(?:^|\s)(?:"--user-data-dir={0}"|--user-data-dir=(?:"{0}"|{0}))(?=\s|$)' -f $profilePath

$app = [Diagnostics.Process]::Start($start)
$stdout = $app.StandardOutput.ReadToEndAsync()
$stderr = $app.StandardError.ReadToEndAsync()
try {
    $startup = [Diagnostics.Stopwatch]::StartNew()
    while (!(Test-Path -LiteralPath $ready -PathType Leaf)) {
        if ($app.HasExited -or $startup.Elapsed.TotalSeconds -ge 25) {
            throw 'The original WebView2 page did not return its draft.'
        }
        Start-Sleep -Milliseconds 100
    }

    # This profile is unique to the app we launched. Require the exact owner,
    # profile and renderer role before taking a handle to the process.
    $webview = @(Get-CimInstance Win32_Process -Filter "Name = 'msedgewebview2.exe'")
    $browsers = @($webview | Where-Object {
        $_.ParentProcessId -eq $app.Id -and $_.CommandLine -match $profileFlag -and
            $_.CommandLine -notmatch '(?:^|\s)--type='
    })
    if ($browsers.Count -ne 1) {
        $direct = @($webview | Where-Object ParentProcessId -eq $app.Id).Count
        $profileCandidates = @($webview | Where-Object { $_.CommandLine -match $profileFlag }).Count
        throw "Could not identify one WebView2 browser for the private fixture profile (direct children=$direct, exact profile flags=$profileCandidates)."
    }
    $browser = $browsers[0]
    $renderers = @($webview | Where-Object {
        $_.ParentProcessId -eq $browser.ProcessId -and $_.ExecutablePath -and $_.ExecutablePath -eq $browser.ExecutablePath -and
            $_.CommandLine -match '(?:^|\s)--type=renderer(?=\s|$)'
    })
    if ($renderers.Count -ne 1) { throw 'Could not identify one renderer within the private fixture browser.' }
    $candidate = $renderers[0]
    $renderer = [Diagnostics.Process]::GetProcessById([int]$candidate.ProcessId)
    try {
        [void] $renderer.Handle
        if ($renderer.HasExited -or $app.HasExited -or $renderer.ProcessName -ne 'msedgewebview2' -or
            [Math]::Abs(($renderer.StartTime - $candidate.CreationDate).TotalMilliseconds) -gt 1) {
            throw 'The renderer process identity changed after discovery.'
        }
        $renderer.Kill()
        if (!$renderer.WaitForExit(5000)) { throw 'The private fixture renderer did not exit.' }
    }
    finally { $renderer.Dispose() }

    if (!$app.WaitForExit(35000)) { throw 'The WebView2 recovery fixture did not finish.' }
    if (!$stdout.Wait(5000)) { throw 'The WebView2 recovery fixture did not close its output stream.' }
    if ($app.ExitCode -ne 0 -or $stdout.Result -notmatch '(?m)^PASS: real WebView2 renderer recovery restored the unsaved draft through generated bindings\r?$') {
        throw 'Sharpite did not restore the draft in a replacement WebView2 window.'
    }
}
finally {
    if (!$app.HasExited) { $app.Kill($true) }
    if ($app.WaitForExit(5000)) {
        if ($stdout.Wait(5000)) { Write-Host $stdout.Result.TrimEnd() }
        if ($stderr.Wait(5000) -and $stderr.Result) { Write-Host $stderr.Result.TrimEnd() }
    }
    $app.Dispose()
}
