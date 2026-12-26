#Requires -Version 7.3
# Offline contract tests. Replace the network clients in this script's scope.
$ErrorActionPreference = 'Stop'
. "$PSScriptRoot/release.ps1"

function Assert-Rejected([scriptblock] $Action, [string] $Reason) {
    try { & $Action }
    catch {
        if ($_.Exception.Message.Contains($Reason)) { return }
        throw
    }
    throw "Expected a release failure containing '$Reason'."
}

$version = '0.1.3'
$commit = 'a' * 40
if ($releasePackages -cnotcontains 'Sharpite.WebHost') { throw 'The release must include Sharpite.WebHost.' }
foreach ($tag in 'v0.0.0', 'v1.2.3', 'v2.0.0-rc.1', 'v12.34.56-beta-2') {
    if ((Get-ReleaseVersion $tag) -cne $tag.Substring(1)) { throw "Incorrect version for $tag." }
}
foreach ($tag in '', '1.2.3', 'V1.2.3', 'v01.2.3', 'v1.2', 'v1.2.3.4', 'v1.2.3-beta.01', 'v1.2.3+meta',
                 'v1.2.3-', 'v1.2.3-rc..1', 'v1.2.3/../other', "v1.2.3`nversion=4.5.6") {
    Assert-Rejected { Get-ReleaseVersion $tag } 'Expected a version tag'
}
$notes = Get-ReleaseNotes $version
foreach ($id in $releasePackages) {
    if (!$notes.Contains("https://www.nuget.org/packages/$id/$version)")) { throw "Missing $id link." }
}
foreach ($plugin in $npmPlugins) {
    if (!$notes.Contains("https://www.npmjs.com/package/@sharpite/$plugin/v/$version)")) { throw "Missing npm link for $plugin." }
}
Assert-Rejected { Get-ReleaseNotes '../release' } 'Expected an exact package version'
Assert-Rejected { Get-ReleaseNotes 'v0.1.1' } 'Expected an exact package version'

$state = @{ tag = ''; published = $false; writes = 0; scenario = 'missing' }
function Invoke-WebRequest($Uri, [switch] $SkipHttpErrorCheck, $TimeoutSec) {
    if ($Uri -match '^https://registry.npmjs.org/@sharpite%2f(vite|razor-interop)$') {
        $plugin = $Matches[1]
        if ($plugin -eq 'razor-interop' -and $state.scenario -eq 'npm missing') { return @{ StatusCode = 404 } }
        $source = if ($state.scenario -eq 'npm wrong commit') { 'f' * 40 } else { $commit }
        $hash = if ($state.scenario -eq 'npm wrong hash') { 'sha512-incorrect' } else { 'sha512-AQ==' }
        $entry = @{name = "@sharpite/$plugin"; version = $version; sharpiteCommit = $source; dist = @{integrity = $hash}}
        $tag = if ($version.Contains('-')) { 'next' } else { 'latest' }
        $target = if ($state.scenario -eq 'npm wrong tag') { '0.0.1' } else { $version }
        $info = @{ versions = @{ $version = $entry }; 'dist-tags' = @{ $tag = $target } }
        return @{StatusCode = 200; Content = ($info | ConvertTo-Json -Depth 6)}
    }
    if ($Uri -match '/v3-flatcontainer/([^/]+)/') {
        $id = $releasePackages -eq $Matches[1] | Select-Object -First 1
        $source = $commit
        if ($id -eq 'Sharpite.Chromium.win-x64') {
            if ($state.scenario -eq 'missing') { return @{ StatusCode = 404 } }
            if ($state.scenario -eq 'wrong commit') { $source = 'b' * 40 }
        }
        $spec = "<package><metadata><id>$id</id><version>$version</version><repository url='https://github.com/$releaseRepository.git' commit='$source'/></metadata></package>"
        return @{ StatusCode = 200; Content = $spec }
    }
    if ($Uri -match '/registration5-gz-semver2/') {
        if ($state.scenario -eq 'indexing') { return @{ StatusCode = 404 } }
        return @{ StatusCode = 200; Content = (@{ listed = $state.scenario -ne 'unlisted' } | ConvertTo-Json) }
    }
    throw "Unexpected NuGet request $Uri."
}

function gh {
    switch -Wildcard ("$args") {
        'api */git/matching-refs/tags/*' { if ($state.tag) { "refs/tags/v$version" }; return }
        'api */commits/refs/tags/*' { return $state.tag }
        'api */releases --paginate *' { if ($state.published) { "v$version" }; return }
        'release create *' {
            if ($state.tag -ne $commit -or $state.published -or $args[2] -ne "v$version" -or
                '--verify-tag' -notin $args -or '--target' -in $args -or
                ($input -join "`n") -cne $notes) { throw 'Unexpected GitHub release.' }
            $state.prerelease = '--prerelease' -in $args
            $state.generate = '--generate-notes' -in $args
            $state.published = $true
            $state.writes++
            return
        }
        'release view *' {
            $body = if ($state.generate) { "$notes`n`nChanges from GitHub" } else { $notes }
            return @{ tagName = "v$version"; isDraft = $false; isPrerelease = $state.prerelease
                body = $body; url = 'offline' } | ConvertTo-Json
        }
        default { throw "Unexpected GitHub request $args." }
    }
}

function Assert-NpmArchives { }
function Get-FileHash { @{ Hash = '01' } }
function npm {
    if ($state.scenario -ne 'npm missing' -or $args[0] -ne 'publish' -or
        $args[1] -ne "offline/sharpite-razor-interop-$version.tgz" -or '--ignore-scripts' -notin $args -or
        $args[$args.IndexOf('--tag') + 1] -ne 'latest') { throw 'Unexpected npm write.' }
    $state.scenario = 'ready'
    $state.npmWrites++
}

$publishPlugins = { Publish-NpmPlugins 'offline' $version $commit }
$state.scenario = 'npm wrong hash'
Assert-Rejected $publishPlugins 'Unexpected npm integrity'
$state.scenario = 'npm wrong commit'
Assert-Rejected $publishPlugins 'Unexpected npm identity'
$state.scenario = 'npm wrong tag'
Assert-Rejected $publishPlugins 'Expected @sharpite/vite latest'
$state.scenario = 'npm missing'
Assert-Rejected { Publish-GitHubRelease $version $commit -WaitMinutes 0 } 'Missing public npm packages'
& $publishPlugins
& $publishPlugins
if ($state.npmWrites -ne 1 -or (Get-NpmTag '1.2.3-beta.1') -ne 'next') { throw 'Incorrect npm retry or tag.' }

$state.scenario = 'missing'
$publish = { Publish-GitHubRelease $version $commit -WaitMinutes 0 }
Assert-Rejected $publish 'indexing timed out for Sharpite.Chromium.win-x64'
$state.scenario = 'indexing'
Assert-Rejected $publish 'indexing timed out'
$state.scenario = 'wrong commit'
Assert-Rejected $publish 'Unexpected package identity'
$state.scenario = 'unlisted'
Assert-Rejected $publish 'is unlisted'
$state.scenario = 'ready'
$state.tag = 'c' * 40
Assert-Rejected $publish 'points to'
if ($state.writes) { throw 'A rejected release wrote to GitHub.' }

$state.tag = ''
Assert-Rejected $publish 'Missing release tag'
if ($state.writes) { throw 'A deleted tag was recreated.' }
$state.tag = $commit
& $publish
& $publish
if ($state.writes -ne 1 -or $state.prerelease -or $state.generate) { throw 'Retry did not preserve the stable release.' }

# A tag without a hand-written notes file uses GitHub's generated changes and the registry links.
$version = '99.98.97-rc.1'
$notes = Get-ReleaseNotes $version
$state.published = $false
& $publish
& $publish
if ($state.writes -ne 2 -or !$state.prerelease -or !$state.generate) { throw 'Expected a prerelease on the existing tag.' }
Write-Host 'PASS: release notes, npm integrity, package indexing, revision checks, tags, retries and prereleases'
