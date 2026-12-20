#Requires -Version 7.3
# Run in a separate process to isolate the template engine and NuGet package cache.
param(
    [string] $Packages = "$PSScriptRoot/../artifacts/packages",
    [Parameter(Mandatory)] [string] $Version,
    [ValidateSet('android-x64', 'android-arm64')] [string] $Runtime = 'android-x64'
)

$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
$packages = (Resolve-Path -LiteralPath $Packages).Path
$cache = if ($env:NUGET_PACKAGES) { $env:NUGET_PACKAGES } else { "$HOME/.nuget/packages" }
foreach ($id in 'Sharpite', 'Sharpite.Android', 'Sharpite.Templates') {
    if (!(Test-Path -LiteralPath "$packages/$id.$Version.nupkg")) {
        throw "Missing $id.$Version.nupkg in $packages."
    }
}

$test = (New-Item -ItemType Directory -Path (Join-Path ([IO.Path]::GetTempPath()) "sharpite-android-$([Guid]::NewGuid().ToString('N'))")).FullName
$env:DOTNET_CLI_HOME = "$test/home"
$env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'
$env:DOTNET_GENERATE_ASPNET_CERTIFICATE = 'false'
$env:DOTNET_ADD_GLOBAL_TOOLS_TO_PATH = 'false'
$env:NUGET_PACKAGES = "$test/packages"
$feed = [Security.SecurityElement]::Escape($packages)
$fallback = [Security.SecurityElement]::Escape($cache)
Set-Content "$test/NuGet.Config" @"
<configuration>
  <packageSources>
    <clear />
    <add key="local" value="$feed" />
    <add key="cache" value="$fallback" />
  </packageSources>
  <packageSourceMapping>
    <packageSource key="local"><package pattern="Sharpite" /><package pattern="Sharpite.*" /></packageSource>
    <packageSource key="cache"><package pattern="*" /></packageSource>
  </packageSourceMapping>
</configuration>
"@

Push-Location -LiteralPath $test
try {
    dotnet new install "Sharpite.Templates@$Version"
    dotnet new sharpite-android -n 'Packaged.Android' --application-id org.sharpite.packaged --no-update-check
    $app = "$test/Packaged.Android"
    dotnet build "$app/Packaged.Android.csproj" -r $Runtime -p:EmbedAssembliesIntoApk=true -p:NuGetAudit=false
    $restored = Get-Content "$app/obj/project.assets.json" -Raw | ConvertFrom-Json
    foreach ($id in 'Sharpite', 'Sharpite.Android') {
        if ($restored.libraries."$id/$Version".type -cne 'package') {
            throw "$id $Version did not restore as a package."
        }
    }
    $apk = Get-ChildItem "$app/bin/Debug/net11.0-android/$Runtime" -Filter 'org.sharpite.packaged-Signed.apk' -Recurse |
        Select-Object -First 1
    if (!$apk) { throw "The Android starter did not produce an installable $Runtime APK." }
    Write-Host "PASS: Packaged Android starter built for $Runtime."
    Write-Host $apk.FullName
} finally {
    Pop-Location
}
