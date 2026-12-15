# Run in a separate process to isolate the template engine and NuGet package cache.
$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
$root = (Resolve-Path "$PSScriptRoot/..").Path
$packages = "$root/artifacts/packages"
$test = "$root/artifacts/consumers/$([Guid]::NewGuid().ToString('N'))"
$cache = if ($env:NUGET_PACKAGES) { $env:NUGET_PACKAGES } else { "$HOME/.nuget/packages" }
$env:DOTNET_CLI_HOME = "$test/home"
$env:DOTNET_GENERATE_ASPNET_CERTIFICATE = 'false'
$env:DOTNET_ADD_GLOBAL_TOOLS_TO_PATH = 'false'
$env:NUGET_PACKAGES = "$test/packages"
New-Item -ItemType Directory -Path $test | Out-Null
Set-Content "$test/Directory.Build.props" '<Project />'
$templates = Get-Item "$packages/Sharpite.Templates.*.nupkg"
$framework = Get-Item "$packages/Sharpite.[0-9]*.nupkg"
$archive = [IO.Compression.ZipFile]::OpenRead($framework.FullName)
try {
    if ($archive.Entries.FullName -match '(^|/)Microsoft\.CodeAnalysis[^/]*\.dll$') {
        throw 'Packaging SDK-specific Roslyn binaries prevents using this package on other platforms.'
    }
} finally {
    $archive.Dispose()
}
dotnet new install $templates.FullName
foreach ($frontend in 'html', 'razor', 'vite') {
    $project = "$test/Example$frontend"
    dotnet new sharpite -n "Example$frontend" -o $project --frontend $frontend --no-update-check
    if (Test-Path "$project/wwwroot") { throw 'Unexpected wwwroot in project.' }
    if ($frontend -eq 'vite') {
        # The plugin has not been published. Use this checkout in the disposable app.
        $file = "$project/frontend/package.json"
        $json = Get-Content -Raw $file | ConvertFrom-Json
        $json.devDependencies.'@sharpite/vite' = 'file:' + [IO.Path]::GetRelativePath("$project/frontend", "$root/web/vite").Replace('\', '/')
        $json | ConvertTo-Json -Depth 10 | Set-Content $file
        bun install --cwd "$project/frontend" --ignore-scripts
    }
    dotnet restore $project --source $packages --source $cache -p:NuGetAudit=false
    dotnet build $project --no-restore -p:UseSharedCompilation=false
    if (!(Test-Path "$project/obj/Sharpite/types/bindings.d.ts")) { throw "Missing $frontend declarations." }
    $rid = [Runtime.InteropServices.RuntimeInformation]::RuntimeIdentifier
    if (!(Test-Path "$project/bin/Debug/net11.0/runtimes/$rid/native/*sharpite_native.*")) { throw "Missing $rid adapter." }
    if ($frontend -eq 'vite') { node "$project/frontend/node_modules/typescript/bin/tsc" -p "$project/frontend" }
}
