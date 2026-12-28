# Run in a separate process: all tool state and NuGet caches belong to this disposable fixture.
param(
    [Parameter(Mandatory)][string] $Package,
    [string] $PreviousRelease,
    [string] $Artifacts = "$PSScriptRoot/../artifacts/cli-upgrades"
)

$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
$packagePath = (Resolve-Path -LiteralPath $Package).Path
if (!(Test-Path -LiteralPath $packagePath -PathType Leaf)) { throw 'Supply a Sharpite.Cli nupkg file.' }
$root = [IO.Path]::GetFullPath($Artifacts)
$test = Join-Path $root ([Guid]::NewGuid().ToString('N'))
$feed = Join-Path $test 'feed'
$tools = Join-Path $test 'tools'
New-Item -ItemType Directory -Path $feed -Force | Out-Null
$env:DOTNET_CLI_HOME = Join-Path $test 'home'
$env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'
$env:DOTNET_SKIP_FIRST_TIME_EXPERIENCE = '1'
$env:DOTNET_GENERATE_ASPNET_CERTIFICATE = 'false'
$env:DOTNET_ADD_GLOBAL_TOOLS_TO_PATH = 'false'
$env:NUGET_PACKAGES = Join-Path $test 'packages'
$env:NUGET_HTTP_CACHE_PATH = Join-Path $test 'http-cache'
$env:NUGET_PLUGINS_CACHE_PATH = Join-Path $test 'plugins-cache'
$env:NUGET_SCRATCH = Join-Path $test 'scratch'
$escapedFeed = [Security.SecurityElement]::Escape($feed)
$config = Join-Path $test 'NuGet.Config'
Set-Content -LiteralPath $config -Encoding utf8 -Value @"
<?xml version="1.0" encoding="utf-8"?>
<configuration><packageSources><clear /><add key="fixture" value="$escapedFeed" /></packageSources></configuration>
"@
Set-Content -LiteralPath (Join-Path $test 'Directory.Build.props') -Value '<Project />'

function Read-ToolMetadata([IO.Compression.ZipArchive] $archive) {
    $entries = @($archive.Entries | Where-Object { $_.FullName -eq 'Sharpite.Cli.nuspec' })
    if ($entries.Count -ne 1) { throw 'The fixture must contain one Sharpite.Cli.nuspec.' }
    $reader = [IO.StreamReader]::new($entries[0].Open())
    try { $metadata = [xml] $reader.ReadToEnd() } finally { $reader.Dispose() }
    if ($metadata.package.metadata.id -cne 'Sharpite.Cli') { throw 'The fixture package ID must be Sharpite.Cli.' }
    $metadata
}

function Assert-ToolVersion([string] $expected) {
    $list = @(dotnet tool list --tool-path $tools)
    $entry = @($list | Where-Object { $_ -match '^sharpite\.cli\s+' })
    if ($entry.Count -ne 1 -or $entry[0] -notmatch "^sharpite\.cli\s+$([regex]::Escape($expected))\s+") {
        throw "Expected installed Sharpite.Cli package $expected. Got: $($list -join ' | ')"
    }
}

$cli = if ($IsWindows) { Join-Path $tools 'sharpite.exe' } else { Join-Path $tools 'sharpite' }
if ($PreviousRelease) {
    $versions = foreach ($release in (Resolve-Path -LiteralPath $PreviousRelease).Path, $packagePath) {
        $archive = [IO.Compression.ZipFile]::OpenRead($release)
        try { $version = (Read-ToolMetadata $archive).package.metadata.version }
        finally { $archive.Dispose() }
        if ($version -notmatch '^\d+\.\d+\.\d+$') { throw 'Both packages must be stable releases.' }
        Copy-Item -LiteralPath $release -Destination (Join-Path $feed "Sharpite.Cli.$version.nupkg")
        $version
    }
    if ([version]$versions[0] -ge [version]$versions[1]) { throw 'The previous release must be older than the target release.' }
    Push-Location $test
    try {
        dotnet tool install Sharpite.Cli --version $versions[0] --tool-path $tools --configfile $config
        Assert-ToolVersion $versions[0]
        & $cli --help | Out-Null
        dotnet tool update Sharpite.Cli --tool-path $tools --configfile $config
        Assert-ToolVersion $versions[1]
        & $cli --help | Out-Null
        Write-Host "Released CLI upgraded from $($versions[0]) to $($versions[1]); fixture artifacts: $test"
    } finally { Pop-Location }
    return
}

# Only the package metadata changes. The executable remains the supplied fixture build,
# so installed versions must be checked via dotnet tool list rather than --version.
foreach ($version in @('41.0.0', '41.1.0', '41.2.0', '42.0.0-preview.1')) {
    $destination = Join-Path $feed "Sharpite.Cli.$version.nupkg"
    Copy-Item -LiteralPath $packagePath -Destination $destination
    $archive = [IO.Compression.ZipFile]::Open($destination, [IO.Compression.ZipArchiveMode]::Update)
    try {
        if ($archive.GetEntry('.signature.p7s')) { throw 'The test fixture must be an unsigned nupkg.' }
        $xml = Read-ToolMetadata $archive
        $xml.package.metadata.version = $version
        $archive.GetEntry('Sharpite.Cli.nuspec').Delete()
        $entry = $archive.CreateEntry('Sharpite.Cli.nuspec')
        $writer = [IO.StreamWriter]::new($entry.Open(), [Text.UTF8Encoding]::new($false))
        try { $xml.Save($writer) } finally { $writer.Dispose() }
    } finally { $archive.Dispose() }
}

Push-Location $test
try {
    dotnet tool install Sharpite.Cli --version 41.0.0 --tool-path $tools --configfile $config
    Assert-ToolVersion '41.0.0'
    & $cli --help | Out-Null

    dotnet tool update Sharpite.Cli --version 41.1.0 --tool-path $tools --configfile $config
    Assert-ToolVersion '41.1.0'
    # The unpinned update must select the highest stable, not the higher preview.
    dotnet tool update Sharpite.Cli --tool-path $tools --configfile $config
    Assert-ToolVersion '41.2.0'
    dotnet tool update Sharpite.Cli --version 42.0.0-preview.1 --tool-path $tools --configfile $config
    Assert-ToolVersion '42.0.0-preview.1'

    $PSNativeCommandUseErrorActionPreference = $false
    try { dotnet tool update Sharpite.Cli --version 99.0.0 --tool-path $tools --configfile $config 2>&1 | Out-Host; $failure = $LASTEXITCODE }
    finally { $PSNativeCommandUseErrorActionPreference = $true }
    if ($failure -eq 0) { throw 'An unavailable version unexpectedly installed.' }
    Assert-ToolVersion '42.0.0-preview.1'
    & $cli --help | Out-Null
    Write-Host "CLI upgrade checks passed; fixture artifacts: $test"
} finally { Pop-Location }
