#Requires -Version 7.3
# Offline contract tests. Replace both network clients in this script's scope.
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

$version = '0.1.1'
$commit = 'a' * 40
$notes = Get-ReleaseNotes $version
foreach ($id in $releasePackages) {
    if (!$notes.Contains("https://www.nuget.org/packages/$id/$version)")) { throw "Missing $id link." }
}
Assert-Rejected { Get-ReleaseNotes '../release' } 'Expected an exact package version'
Assert-Rejected { Get-ReleaseNotes 'v0.1.1' } 'Expected an exact package version'

$state = @{ tag = ''; published = $false; writes = 0; scenario = 'missing' }
function Invoke-WebRequest($Uri, [switch] $SkipHttpErrorCheck, $TimeoutSec) {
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
        'api */git/refs -f *' {
            if ($state.tag -or "ref=refs/tags/v$version" -notin $args -or "sha=$commit" -notin $args) {
                throw 'Unexpected tag creation.'
            }
            $state.tag = $commit
            $state.writes++
            return
        }
        'release create *' {
            if ($state.tag -ne $commit -or $state.published -or $args[2] -ne "v$version" -or
                '--verify-tag' -notin $args -or ($input -join "`n") -cne $notes) { throw 'Unexpected GitHub release.' }
            $state.prerelease = '--prerelease' -in $args
            $state.published = $true
            $state.writes++
            return
        }
        'release view *' {
            return @{ tagName = "v$version"; isDraft = $false; isPrerelease = $state.prerelease
                body = $notes; url = 'offline' } | ConvertTo-Json
        }
        default { throw "Unexpected GitHub request $args." }
    }
}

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
& $publish
& $publish
if ($state.writes -ne 2 -or $state.prerelease) { throw 'Retry did not preserve the stable release.' }

# Resume after a tag was created but the release request failed.
$version = '0.2.0-rc.1'
function Get-ReleaseNotes { 'Prerelease notes' }
$state.published = $false
& $publish
if ($state.writes -ne 3 -or !$state.prerelease) { throw 'Expected a prerelease on the existing tag.' }
Write-Host 'PASS: release notes, package indexing, revision checks, tags, retries and prereleases'
