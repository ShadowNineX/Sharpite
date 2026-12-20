#Requires -Version 7.3
param(
    [string] $DotNet = 'dotnet',
    [Parameter(Mandatory)] [string] $AndroidSdk,
    [string] $JavaHome = $env:JAVA_HOME,
    [ValidateSet('Java', 'Kotlin', 'Both')] [string] $Plugin = 'Java',
    [string] $KotlinClasspath,
    [string] $KotlinStdlib,
    [ValidateSet('android-x64', 'android-arm64')] [string] $Runtime = 'android-x64',
    [ValidateSet('Debug', 'Release')] [string] $Configuration = 'Debug',
    [string] $AdbSdk = $AndroidSdk,
    [ValidatePattern('^emulator-[0-9]+$')] [string] $Serial,
    [string] $ExpectedAvd,
    [ValidateRange(1, 65535)] [int] $AdbServerPort = 5037
)

$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
$root = Split-Path $PSScriptRoot -Parent
$sample = Join-Path $root 'samples/Sharpite.AndroidNativePluginDemo'
$suffix = if ($IsWindows) { '.exe' } else { '' }
$AndroidSdk = (Resolve-Path -LiteralPath $AndroidSdk).Path
if (!$JavaHome) { throw 'Set JAVA_HOME or pass -JavaHome.' }
$JavaHome = (Resolve-Path -LiteralPath $JavaHome).Path
$java = Join-Path $JavaHome "bin/java$suffix"
$javac = Join-Path $JavaHome "bin/javac$suffix"
$jar = Join-Path $JavaHome "bin/jar$suffix"
if ($Plugin -ne 'Java') {
    if (!$KotlinClasspath -or !$KotlinStdlib) {
        throw 'Pass -KotlinClasspath with the Kotlin compiler and its runtime dependencies, and -KotlinStdlib.'
    }
    $KotlinStdlib = (Resolve-Path -LiteralPath $KotlinStdlib).Path
}
if ($Serial -and !$ExpectedAvd) { throw 'Pass -ExpectedAvd when verifying on a disposable emulator.' }
$platform = Get-ChildItem (Join-Path $AndroidSdk 'platforms') -Directory -Filter 'android-*' |
    Where-Object { $_.Name -match '^android-[0-9]+(\.[0-9]+)?$' -and (Test-Path -LiteralPath (Join-Path $_.FullName 'android.jar')) } |
    Sort-Object { [version] (($_.Name -replace '^android-', '') + $(if ($_.Name -notmatch '\.') { '.0' })) } -Descending |
    Select-Object -First 1
if (!$platform) { throw "No installed Android API platform found under $AndroidSdk." }
$androidJar = Join-Path $platform.FullName 'android.jar'
$id = 'org.sharpite.nativeplugindemo'
$variants = if ($Plugin -eq 'Both') { 'Java', 'Kotlin' } else { @($Plugin) }
$env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'
$env:DOTNET_GENERATE_ASPNET_CERTIFICATE = 'false'

function Test-NativePluginApk([string] $Apk, [string] $Language) {
    $adb = Join-Path $AdbSdk "platform-tools/adb$suffix"
    $device = @('-P', $AdbServerPort, '-s', $Serial)
    if ((& $adb @device emu avd name | Select-Object -First 1) -cne $ExpectedAvd) {
        throw "The selected emulator is not $ExpectedAvd."
    }
    & $adb @device install -r $Apk | Write-Host
    & $adb @device shell am force-stop $id
    $activity = (& $adb @device shell cmd package resolve-activity --brief $id | Select-Object -Last 1).Trim()
    if (!$activity.StartsWith("$id/", [StringComparison]::Ordinal)) { throw 'The demo activity was not found.' }
    & $adb @device shell am start -W -n $activity | Out-Null
    $dump = '/data/local/tmp/sharpite-native-plugin.xml'
    $deadline = [DateTime]::UtcNow.AddSeconds(40)
    $last = @()
    do {
        $xml = & {
            $PSNativeCommandUseErrorActionPreference = $false
            & $adb @device shell uiautomator dump $dump 2>$null | Out-Null
            if ($LASTEXITCODE -eq 0) { (& $adb @device shell cat $dump) -join "`n" }
        }
        if ($xml) {
            $nodes = ([xml] $xml).SelectNodes('//node')
            $last = @($nodes | ForEach-Object { $_.text; $_.'content-desc' } | Where-Object { $_ })
            $expected = "PASS: $($Language.ToLowerInvariant()) callback and native event"
            if ($last -ccontains $expected) {
                Write-Host "$expected ($Configuration, $Runtime)"
                return
            }
            if ($last -match '^FAIL:') { throw (($last -match '^FAIL:') -join ', ') }
        }
        Start-Sleep -Milliseconds 400
    } while ([DateTime]::UtcNow -lt $deadline)
    throw "The native plugin probe timed out. Last displayed text: $($last -join ', ')"
}

$inputs = (New-Item -ItemType Directory -Path "$root/artifacts/android-native-plugin-inputs-$([Guid]::NewGuid().ToString('N'))").FullName
foreach ($language in $variants) {
    $work = (New-Item -ItemType Directory -Path "$inputs/$language").FullName
    $classes = (New-Item -ItemType Directory -Path "$work/classes").FullName
    if ($language -eq 'Java') {
        & $javac --release 11 -classpath $androidJar -d $classes "$sample/native/common/Completion.java" "$sample/native/java/PluginFixture.java"
        $archive = "$work/plugin.jar"
        & $jar cf $archive -C $classes .
        $runtimeArchive = ''
    } else {
        & $javac --release 11 -d $classes "$sample/native/common/Completion.java"
        $compileClasspath = $classes, $androidJar, $KotlinStdlib -join [IO.Path]::PathSeparator
        $compilerArgs = @('-cp', $KotlinClasspath, 'org.jetbrains.kotlin.cli.jvm.K2JVMCompiler',
            '-no-stdlib', '-no-reflect', '-jvm-target', '11', '-classpath', $compileClasspath,
            '-d', $classes, "$sample/native/kotlin/PluginFixture.kt")
        & $java @compilerArgs
        & $jar cf "$work/classes.jar" -C $classes .
        '<manifest xmlns:android="http://schemas.android.com/apk/res/android" package="org.sharpite.nativeplugin" />' |
            Set-Content "$work/AndroidManifest.xml"
        $archive = "$work/plugin.aar"
        & $jar cMf $archive -C $work AndroidManifest.xml -C $work classes.jar
        $runtimeArchive = $KotlinStdlib
    }

    $app = (New-Item -ItemType Directory -Path "$root/artifacts/android-native-plugin-$($language.ToLowerInvariant())-$([Guid]::NewGuid().ToString('N'))").FullName
    Copy-Item "$sample/Sharpite.AndroidNativePluginDemo.csproj", "$sample/MainActivity.cs", "$sample/NativePlugin.cs" $app
    Copy-Item "$sample/frontend" $app -Recurse
    New-Item -ItemType Directory "$app/binding" | Out-Null
    Copy-Item "$sample/binding/Sharpite.AndroidNativePluginDemo.Binding.csproj" "$app/binding"
    $buildArgs = @('build', "$app/Sharpite.AndroidNativePluginDemo.csproj", '-c', $Configuration, '-r', $Runtime, '-m:1',
        '-p:UseSharedCompilation=false', '-p:NuGetAudit=false', '-p:EmbedAssembliesIntoApk=true', '-p:AndroidPackageFormats=apk',
        "-p:AndroidSdkDirectory=$AndroidSdk", "-p:JavaSdkDirectory=$JavaHome",
        "-p:NativePluginArchive=$archive", "-p:NativePluginRuntime=$runtimeArchive")
    & $DotNet @buildArgs
    $apk = Get-ChildItem "$app/bin/$Configuration/net11.0-android/$Runtime" -Filter "$id-Signed.apk" -Recurse |
        Select-Object -First 1
    if (!$apk) { throw "The $language plugin demo did not produce an installable APK." }
    Write-Output $apk.FullName
    if ($Serial) { Test-NativePluginApk $apk.FullName $language }
}
