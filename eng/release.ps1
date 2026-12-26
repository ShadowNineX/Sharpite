#Requires -Version 7.3
# Shared by the release jobs. Loading this file never publishes anything.
. "$PSScriptRoot/npm.ps1"
$releaseRepository = 'ShadowNineX/Sharpite'
$releasePackages = 'Sharpite', 'Sharpite.Razor', 'Sharpite.WebHost', 'Sharpite.Cli', 'Sharpite.Chromium.win-x64',
    'Sharpite.Chromium.linux-x64', 'Sharpite.Templates'

function Get-ReleaseVersion([string] $Tag) {
    # Keep one canonical spelling across Git, npm and NuGet. Numeric identifiers have no leading zeroes.
    $number = '(?:0|[1-9][0-9]*)'
    $identifier = "(?:$number|[0-9]*[A-Za-z-][A-Za-z0-9-]*)"
    if ($Tag -cnotmatch "^v$number\.$number\.$number(?:-$identifier(?:\.$identifier)*)?\z") {
        throw 'Expected a version tag like v1.2.3 or v1.2.3-rc.1.'
    }
    return $Tag.Substring(1)
}

function Get-ReleaseNotes([string] $Version) {
    try { $null = Get-ReleaseVersion "v$Version" } catch {
        throw 'Expected an exact package version without a v prefix.'
    }
    $file = "$PSScriptRoot/../docs/releases/$Version.md"
    $notes = if (Test-Path -LiteralPath $file) { Get-Content -Raw -LiteralPath $file } else { "Sharpite $Version" }
    if ([string]::IsNullOrWhiteSpace($notes)) { throw "Missing release notes for $Version." }
    $links = foreach ($id in $releasePackages) {
        "- [$id](https://www.nuget.org/packages/$id/$Version)"
    }
    $npmLinks = foreach ($plugin in $npmPlugins) {
        "- [@sharpite/$plugin](https://www.npmjs.com/package/@sharpite/$plugin/v/$Version)"
    }
    $notes.Trim().Replace("`r`n", "`n") + "`n`n## NuGet packages`n`n" + ($links -join "`n") +
        "`n`n## npm packages`n`n" + ($npmLinks -join "`n")
}

function Assert-PackageSource($Metadata, $Id, $Version, $Commit) {
    if ($Metadata.id -cne $Id -or $Metadata.version -cne $Version -or
        $Metadata.repository.commit -cne $Commit -or
        $Metadata.repository.url -cne "https://github.com/$releaseRepository.git") {
        throw "Unexpected package identity or revision for $Id $Version. Expected $releaseRepository at $Commit."
    }
}

function Assert-ReleaseArchives($Directory, $Version, $Commit) {
    foreach ($id in $releasePackages) {
        $extensions = if ($id -in 'Sharpite', 'Sharpite.Razor', 'Sharpite.WebHost') { 'nupkg', 'snupkg' } else { 'nupkg' }
        foreach ($extension in $extensions) {
            $file = "$Directory/$id.$Version.$extension"
            $zip = [IO.Compression.ZipFile]::OpenRead($file)
            try {
                $reader = [IO.StreamReader]::new($zip.GetEntry("$id.nuspec").Open())
                try { $meta = ([xml]$reader.ReadToEnd()).package.metadata } finally { $reader.Dispose() }
                Assert-PackageSource $meta $id $Version $Commit
                Write-Host "Verified $file for $Commit"
            } finally { $zip.Dispose() }
        }
    }
}

function Get-PendingPackages($Ids, $Version, $Commit) {
    foreach ($id in $Ids) {
        $name = $id.ToLowerInvariant()
        $v = $Version.ToLowerInvariant()
        $url = "https://api.nuget.org/v3-flatcontainer/$name/$v/$name.nuspec"
        $spec = Invoke-WebRequest $url -SkipHttpErrorCheck -TimeoutSec 30
        if ($spec.StatusCode -eq 404) { $id; continue }
        if ($spec.StatusCode -ne 200) { throw "NuGet returned HTTP $($spec.StatusCode) for $url." }
        Assert-PackageSource ([xml]$spec.Content).package.metadata $id $Version $Commit

        # Package files may appear before the .NET CLI can discover them.
        $url = "https://api.nuget.org/v3/registration5-gz-semver2/$name/$v.json"
        $registration = Invoke-WebRequest $url -SkipHttpErrorCheck -TimeoutSec 30
        if ($registration.StatusCode -eq 404) { $id; continue }
        if ($registration.StatusCode -ne 200) { throw "NuGet returned HTTP $($registration.StatusCode) for $url." }
        if (($registration.Content | ConvertFrom-Json).listed -ne $true) { throw "$id $Version is unlisted." }
    }
}

function Test-ReleaseTag($Tag, $Commit) {
    $refs = gh api "repos/$releaseRepository/git/matching-refs/tags/$Tag" --jq '.[].ref'
    if ($refs -cnotcontains "refs/tags/$Tag") { return $false }
    # Resolve annotated and lightweight tags to the underlying commit.
    $actual = gh api "repos/$releaseRepository/commits/refs/tags/$Tag" --jq '.sha'
    if ($actual -cne $Commit) { throw "Tag $Tag points to $actual instead of $Commit." }
    return $true
}

function Assert-ReleaseTag($Tag, $Commit) {
    if (!(Test-ReleaseTag $Tag $Commit)) { throw "Missing release tag $Tag. Refusing to recreate it." }
}

function Publish-GitHubRelease($Version, $Commit, [int] $WaitMinutes = 45) {
    $ErrorActionPreference = 'Stop'
    $PSNativeCommandUseErrorActionPreference = $true
    $notes = Get-ReleaseNotes $Version
    $tag = "v$Version"
    $prerelease = $Version.Contains('-')
    $deadline = [DateTime]::UtcNow.AddMinutes($WaitMinutes)
    $pending = $releasePackages
    while ($pending.Count) {
        $pending = @(Get-PendingPackages $pending $Version $Commit)
        if (!$pending.Count) { break }
        if ([DateTime]::UtcNow -ge $deadline) { throw "NuGet indexing timed out for $pending. Rerun the GitHub release job." }
        Write-Host "Waiting for NuGet.org to list $pending"
        Start-Sleep -Seconds 30
    }

    if (@(Get-PendingNpmPlugins $Version $Commit).Count) { throw "Missing public npm packages for $Version." }
    Assert-ReleaseTag $tag $Commit
    $generate = !(Test-Path -LiteralPath "$PSScriptRoot/../docs/releases/$Version.md")
    $existing = gh api "repos/$releaseRepository/releases" --paginate --jq '.[].tag_name'
    if ($existing -cnotcontains $tag) {
        $options = @()
        if ($prerelease) { $options += '--prerelease', '--latest=false' }
        if ($generate) { $options += '--generate-notes' }
        # The existing tag pins the commit. An explicit target can require workflow-write
        # permission if main's workflow files changed while the packages were indexing.
        $notes | gh release create $tag -R $releaseRepository --verify-tag --title "Sharpite $Version" --notes-file - @options
    }

    $release = gh release view $tag -R $releaseRepository --json tagName,isDraft,isPrerelease,body,url | ConvertFrom-Json
    $body = $release.body.Trim().Replace("`r`n", "`n")
    $matchesNotes = $body -ceq $notes -or ($generate -and $body.StartsWith("$notes`n", [StringComparison]::Ordinal))
    if (!(Test-ReleaseTag $tag $Commit) -or $release.tagName -cne $tag -or $release.isDraft -or
        $release.isPrerelease -ne $prerelease -or !$matchesNotes) {
        throw "GitHub release $tag does not match the reviewed release. Check the existing release before retrying."
    }
    Write-Host "Verified $($release.url) at $Commit."
}
