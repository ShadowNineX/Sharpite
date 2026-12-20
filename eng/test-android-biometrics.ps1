#Requires -Version 7.3
# Uses a disposable emulator with English system labels.
[CmdletBinding(DefaultParameterSetName = 'Enrolled')]
param(
    [Parameter(Mandatory)] [string] $AndroidSdk,
    [Parameter(Mandatory)] [string] $Apk,
    [Parameter(Mandatory)] [ValidatePattern('^emulator-[0-9]+$')] [string] $Serial,
    [Parameter(Mandatory)] [string] $ExpectedAvd,
    [Parameter(Mandatory, ParameterSetName = 'Enrolled')] [ValidateRange(1, 2147483647)] [int] $FingerprintId,
    [Parameter(Mandatory, ParameterSetName = 'Unenrolled')] [switch] $WithoutEnrollment,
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
if ((& $adb @device shell wm size | Select-Object -Last 1) -notmatch '(\d+)x(\d+)') {
    throw 'Could not read the emulator display size.'
}
$width = [int] $Matches[1]
$height = [int] $Matches[2]

function Find-Node([string] $Label, [switch] $Scroll) {
    $dump = '/data/local/tmp/sharpite-biometrics.xml'
    $deadline = [DateTime]::UtcNow.AddSeconds(15)
    do {
        $tree = & {
            $PSNativeCommandUseErrorActionPreference = $false
            & $adb @device shell uiautomator dump $dump 2>$null | Out-Null
            if (!$LASTEXITCODE) { [xml] ((& $adb @device shell cat $dump) -join "`n") }
        }
        if ($tree) {
            $nodes = $tree.SelectNodes('//node')
            $node = $nodes | Where-Object { $_.text -eq $Label -or $_.'content-desc' -eq $Label } | Select-Object -First 1
            if ($node) {
                $bounds = [regex]::Matches($node.bounds, '\d+') | ForEach-Object { [int] $_.Value }
                if ($bounds.Count -eq 4 -and $bounds[2] -gt $bounds[0] -and $bounds[3] -gt $bounds[1]) {
                    $y = ($bounds[1] + $bounds[3]) / 2
                    if (!$Scroll -or ($y -gt ($height * 0.05) -and $y -lt ($height * 0.91))) { return $bounds }
                }
            }
            if ($Scroll) {
                $x = [int] ($width * 0.7)
                & $adb @device shell input swipe $x ([int] ($height * 0.79)) $x ([int] ($height * 0.32)) 380
            }
        }
    } while ([DateTime]::UtcNow -lt $deadline)
    $labels = $nodes | Where-Object { $_.password -ne 'true' -and $_.text } | ForEach-Object text
    throw "Did not find '$Label'. Visible text: $($labels -join ', ')"
}

function Tap([string] $Label, [switch] $Scroll) {
    $bounds = Find-Node $Label -Scroll:$Scroll
    & $adb @device shell input tap ([int](($bounds[0] + $bounds[2]) / 2)) ([int](($bounds[1] + $bounds[3]) / 2))
}

& $adb @device install -r (Resolve-Path -LiteralPath $Apk).Path
$component = (& $adb @device shell cmd package resolve-activity --brief $ApplicationId | Select-Object -Last 1).Trim()
if (!$component.StartsWith("$ApplicationId/", [StringComparison]::Ordinal)) { throw "No launcher activity for $ApplicationId." }
& $adb @device shell am force-stop $ApplicationId
& $adb @device shell am start -W -n $component | Out-Null
Tap 'Check biometrics' -Scroll
if ($WithoutEnrollment) {
    Find-Node 'Authentication status: notEnrolled (fingerprint)' -Scroll | Out-Null
    Tap 'Authenticate' -Scroll
    Find-Node 'Authentication is unavailable.' -Scroll | Out-Null
    Write-Output 'PASS: Android reported missing enrollment and rejected authentication without a usable fingerprint.'
} else {
    Find-Node 'Authentication status: ready (fingerprint)' -Scroll | Out-Null
    Tap 'Authenticate' -Scroll
    Find-Node 'Sharpite demo' | Out-Null
    Tap 'Cancel demo authentication'
    Find-Node 'Authentication canceled.' -Scroll | Out-Null
    Tap 'Authenticate' -Scroll
    Find-Node 'Sharpite demo' | Out-Null
    if ((& $adb @device emu finger touch $FingerprintId) -notcontains 'OK') {
        throw 'The verified emulator rejected the synthetic fingerprint.'
    }
    try { Find-Node 'Authentication confirmed.' -Scroll | Out-Null }
    finally { & $adb @device emu finger remove | Out-Null }
    Write-Output 'PASS: Android native biometric status, prompt cancellation, and enrolled fingerprint authentication.'
}
& $adb @device shell getprop ro.build.version.release
& $adb @device shell getprop ro.build.version.sdk
& $adb @device shell getprop ro.product.cpu.abi
& $adb @device shell dumpsys webviewupdate | Select-String 'Current WebView package'
