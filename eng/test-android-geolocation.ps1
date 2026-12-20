#Requires -Version 7.3
# Run against a disposable emulator with a freshly installed demo or its location permission reset.
param(
    [Parameter(Mandatory)] [string] $AndroidSdk,
    [Parameter(Mandatory)] [string] $Apk,
    [Parameter(Mandatory)] [ValidatePattern('^emulator-[0-9]+$')] [string] $Serial,
    [Parameter(Mandatory)] [string] $ExpectedAvd,
    [ValidatePattern('^[a-z][a-z0-9]*(\.[a-z][a-z0-9]*)+$')] [string] $ApplicationId = 'org.sharpite.androiddemo',
    [ValidateRange(1, 65535)] [int] $AdbServerPort = 5037
)

$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
$suffix = if ($IsWindows) { '.exe' } else { '' }
$adb = Join-Path (Resolve-Path -LiteralPath $AndroidSdk).Path "platform-tools/adb$suffix"
$device = @('-P', $AdbServerPort, '-s', $Serial)
if ((& $adb @device emu avd name | Select-Object -First 1) -cne $ExpectedAvd) {
    throw "The selected emulator is not $ExpectedAvd."
}
$size = (& $adb @device shell wm size | Select-Object -Last 1) -match '(\d+)x(\d+)'
if (!$size) { throw 'Could not read the emulator display size.' }
$width = [int] $Matches[1]
$height = [int] $Matches[2]
$scrollX = [int] ($width * 0.7)
$scrollStart = [int] ($height * 0.78)
$scrollEnd = [int] ($height * 0.35)

function Get-View {
    $dump = '/data/local/tmp/sharpite-geolocation.xml'
    $PSNativeCommandUseErrorActionPreference = $false
    & $adb @device shell uiautomator dump $dump 2>$null | Out-Null
    if (!$LASTEXITCODE) { [xml] ((& $adb @device shell cat $dump) -join "`n") }
}

function Find-Node([string] $Label, [switch] $Scroll, [switch] $Actionable) {
    $deadline = [DateTime]::UtcNow.AddSeconds(12)
    do {
        $tree = Get-View
        if ($tree) {
            $nodes = $tree.SelectNodes('//node')
            $match = $nodes | Where-Object { $_.text -eq $Label -or $_.'content-desc' -eq $Label } | Select-Object -First 1
            if ($match) {
                if (!$Actionable) { return $match }
                $bounds = [regex]::Matches($match.bounds, '\d+') | ForEach-Object { [int] $_.Value }
                if ($bounds.Count -eq 4 -and $bounds[2] -gt $bounds[0] -and $bounds[3] -gt $bounds[1]) {
                    $y = ($bounds[1] + $bounds[3]) / 2
                    if ($y -gt ($height * 0.05) -and $y -lt ($height * 0.91)) { return $match }
                }
            }
            if ($Scroll) { & $adb @device shell input swipe $scrollX $scrollStart $scrollX $scrollEnd 380 }
        }
    } while ([DateTime]::UtcNow -lt $deadline)
    throw "Did not find '$Label'. Visible text: $($nodes.text -join ', ')"
}

function Tap-Node($Node) {
    $bounds = [regex]::Matches($Node.bounds, '\d+') | ForEach-Object { [int] $_.Value }
    & $adb @device shell input tap ([int](($bounds[0] + $bounds[2]) / 2)) ([int](($bounds[1] + $bounds[3]) / 2))
}

function Tap([string] $Label) {
    $node = Find-Node $Label -Scroll -Actionable
    Tap-Node $node
}

function Fix([string] $Longitude, [string] $Latitude) {
    $response = & $adb @device emu geo fix $Longitude $Latitude
    if ($response -notcontains 'OK') {
        throw "The verified emulator rejected the synthetic position. Console response: $($response -join ' ')"
    }
}

& $adb @device install -r (Resolve-Path -LiteralPath $Apk).Path
$component = (& $adb @device shell cmd package resolve-activity --brief $ApplicationId | Select-Object -Last 1).Trim()
if (!$component.StartsWith("$ApplicationId/", [StringComparison]::Ordinal)) { throw "No launcher activity for $ApplicationId." }
& $adb @device shell am start -W -n $component | Out-Null
Tap 'Check location permission'
Find-Node 'Location permission: notGranted' -Scroll | Out-Null
Tap 'Read location'
Find-Node 'Location access is denied.' -Scroll | Out-Null
Tap 'Prefer precise location'
Tap 'Request location permission'
Tap-Node (Find-Node 'While using the app')
Find-Node 'Location permission: precise' -Scroll | Out-Null
Write-Output 'Verified denied read and explicit foreground permission.'

Tap 'Read location'
Find-Node 'Waiting for location…' | Out-Null
Fix '-122.41940' '37.77490'
Find-Node 'Location: 37.77490, -122.41940' | Out-Null
Write-Output 'Verified one-shot synthetic location.'
Tap 'Watch location'
Find-Node 'Waiting for location updates…' | Out-Null
Fix '-122.41800' '37.77550'
Find-Node 'Watched location: 37.77550, -122.41800' | Out-Null
Fix '-122.41600' '37.77650'
Find-Node 'Watched location: 37.77650, -122.41600' | Out-Null
Tap 'Stop watching'
Find-Node 'Location watch stopped.' | Out-Null
Fix '-122.41400' '37.77750'
Find-Node 'Location watch stopped.' | Out-Null

Write-Output 'Verified multiple watched locations and explicit watch cancellation.'
Tap 'Watch location'
Find-Node 'Waiting for location updates…' | Out-Null
& $adb @device shell input keyevent KEYCODE_HOME
Start-Sleep -Seconds 2
& $adb @device shell am start -W -n $component | Out-Null
Find-Node 'Location is unavailable.' -Scroll | Out-Null

Write-Output 'PASS: Android native permission, one-shot synthetic location, watched updates, cancellation and foreground lifetime.'
& $adb @device shell getprop ro.build.version.release
& $adb @device shell getprop ro.build.version.sdk
& $adb @device shell getprop ro.product.cpu.abi
& $adb @device shell dumpsys webviewupdate | Select-String 'Current WebView package'
