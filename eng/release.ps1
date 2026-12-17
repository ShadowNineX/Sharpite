#Requires -Version 7.3
# Shared by the two jobs in publish.yml. Loading this file never publishes anything.
. "$PSScriptRoot/npm.ps1"
$releaseRepository = 'ShadowNineX/Sharpite'
$releasePackages = 'Sharpite', 'Sharpite.Razor', 'Sharpite.Cli', 'Sharpite.Chromium.win-x64',
    'Sharpite.Chromium.linux-x64', 'Sharpite.Templates'

function Get-ReleaseNotes([string] $Version) {
    if ($Version -cnotmatch '^(0|[1-9]\d*)\.(0|[1-9]\d*)\.(0|[1-9]\d*)(-[a-zA-Z0-9-]+(\.[a-zA-Z0-9-]+)*)?\z') {
        throw 'Expected an exact package version without a v prefix.'
    }
    $notes = Get-Content -Raw -LiteralPath "$PSScriptRoot/../docs/releases/$Version.md"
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
        $extensions = if ($id -in 'Sharpite', 'Sharpite.Razor') { 'nupkg', 'snupkg' } else { 'nupkg' }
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
    $tagExists = Test-ReleaseTag $tag $Commit
    $existing = gh api "repos/$releaseRepository/releases" --paginate --jq '.[].tag_name'
    if ($existing -cnotcontains $tag) {
        $options = if ($prerelease) { '--prerelease', '--latest=false' } else { @() }
        if (!$tagExists) {
            gh api "repos/$releaseRepository/git/refs" -f "ref=refs/tags/$tag" -f "sha=$Commit" --silent
        }
        $notes | gh release create $tag -R $releaseRepository --verify-tag --target $Commit --title "Sharpite $Version" --notes-file - @options
    }

    $release = gh release view $tag -R $releaseRepository --json tagName,isDraft,isPrerelease,body,url | ConvertFrom-Json
    if (!(Test-ReleaseTag $tag $Commit) -or $release.tagName -cne $tag -or $release.isDraft -or
        $release.isPrerelease -ne $prerelease -or $release.body.Trim().Replace("`r`n", "`n") -cne $notes) {
        throw "GitHub release $tag does not match the reviewed release. Check the existing release before retrying."
    }
    Write-Host "Verified $($release.url) at $Commit."
}
