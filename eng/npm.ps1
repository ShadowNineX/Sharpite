#Requires -Version 7.3
$npmPlugins = 'vite', 'razor-interop'

function New-NpmArchives($Directory, $Version, $Commit) {
    # Stage only the distribution files. The source packages stay private and unversioned.
    $stage = "$PSScriptRoot/../artifacts/npm/$([Guid]::NewGuid().ToString('N'))"
    foreach ($plugin in $npmPlugins) {
        $source = "$PSScriptRoot/../web/$plugin"
        $manifest = Get-Content "$source/package.json" -Raw | ConvertFrom-Json -AsHashtable
        $manifest.Remove('private')
        $manifest.version = $Version
        $manifest.sharpiteCommit = $Commit
        $target = (New-Item -ItemType Directory -Path "$stage/$plugin").FullName
        $manifest | ConvertTo-Json -Depth 10 | Set-Content "$target/package.json"
        Copy-Item "$PSScriptRoot/../LICENSE", "$source/README.md" -Destination $target
        foreach ($path in $manifest.files) {
            Copy-Item "$source/$path" -Destination $target -Recurse
        }
        Push-Location $target
        try {
            bun pm pack --quiet --ignore-scripts --filename "$Directory/sharpite-$plugin-$Version.tgz"
        } finally { Pop-Location }
    }
}

function Assert-NpmArchives($Directory, $Version, $Commit) {
    foreach ($plugin in $npmPlugins) {
        $file = "$Directory/sharpite-$plugin-$Version.tgz"
        $manifest = tar -xOf $file package/package.json | ConvertFrom-Json
        if ($manifest.name -cne "@sharpite/$plugin" -or $manifest.version -cne $Version -or
            $manifest.sharpiteCommit -cne $Commit -or $manifest.private -or $manifest.scripts -or
            $manifest.repository.url -cne 'git+https://github.com/ShadowNineX/Sharpite.git' -or
            $manifest.repository.directory -cne "web/$plugin" -or $manifest.publishConfig.access -cne 'public') {
            throw "Unexpected npm manifest in $file."
        }
        $entries = @(tar -tf $file)
        $required = @('LICENSE', 'README.md', 'dist/index.js', 'dist/index.d.ts')
        if ($plugin -eq 'vite') {
            $required += 'dist/dev.js', 'dist/testing.js', 'dist/testing.d.ts',
                'dist/automation.js', 'dist/automation.d.ts', 'dist/driver.js', 'dist/driver.d.ts'
        }
        else { $required += 'dist/vite.js', 'dist/interop.js', 'adapters/react.ts', 'adapters/vue.ts', 'adapters/svelte.ts' }
        foreach ($path in $required) {
            if ("package/$path" -cnotin $entries) { throw "Missing $path in $file." }
        }
        if ($entries -cnotmatch '^package/(LICENSE|README\.md|package\.json|dist/[\w-]+\.(js|d\.ts)|adapters/(react|vue|svelte)\.ts)$') {
            throw "Unexpected files in $file."
        }
        Write-Host "Verified @sharpite/$plugin $Version for $Commit"
    }
}

function Get-NpmTag($Version) {
    if ($Version.Contains('-')) { return 'next' }
    return 'latest'
}

function Get-PendingNpmPlugins($Version, $Commit, $Directory) {
    $tag = Get-NpmTag $Version
    foreach ($plugin in $npmPlugins) {
        $id = "@sharpite/$plugin"
        $response = Invoke-WebRequest "https://registry.npmjs.org/@sharpite%2f$plugin" -SkipHttpErrorCheck -TimeoutSec 30
        if ($response.StatusCode -eq 404) { $plugin; continue }
        if ($response.StatusCode -ne 200) { throw "npm returned HTTP $($response.StatusCode) for $id." }
        $info = $response.Content | ConvertFrom-Json -AsHashtable
        $manifest = $info.versions[$Version]
        if (!$manifest) { $plugin; continue }
        if ($manifest.name -cne $id -or $manifest.version -cne $Version -or $manifest.sharpiteCommit -cne $Commit) {
            throw "Unexpected npm identity or revision for $id $Version."
        }
        if ($Directory) {
            $hash = Get-FileHash "$Directory/sharpite-$plugin-$Version.tgz" -Algorithm SHA512
            $integrity = 'sha512-' + [Convert]::ToBase64String([Convert]::FromHexString($hash.Hash))
            if ($manifest.dist.integrity -cne $integrity) { throw "Unexpected npm integrity for $id $Version." }
        }
        if ($info.'dist-tags'[$tag] -cne $Version) { throw "Expected $id $tag to point to $Version." }
    }
}

function Publish-NpmPlugins($Directory, $Version, $Commit) {
    $ErrorActionPreference = 'Stop'
    $PSNativeCommandUseErrorActionPreference = $true
    Assert-NpmArchives $Directory $Version $Commit
    $tag = Get-NpmTag $Version
    # Check both before writing either. A retry may find one or both already published.
    $pending = @(Get-PendingNpmPlugins $Version $Commit $Directory)
    foreach ($plugin in $pending) {
        npm publish "$Directory/sharpite-$plugin-$Version.tgz" --registry=https://registry.npmjs.org/ --access public --tag $tag --ignore-scripts
    }
    $deadline = [DateTime]::UtcNow.AddMinutes(5)
    while (@(Get-PendingNpmPlugins $Version $Commit $Directory).Count) {
        if ([DateTime]::UtcNow -ge $deadline) { throw 'Timed out waiting for the npm registry.' }
        Start-Sleep -Seconds 15
    }
    Write-Host "Verified both public npm packages against the tested archives for $Version."
}
