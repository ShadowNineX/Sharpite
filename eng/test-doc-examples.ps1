# Run from test-packages.ps1 with the candidate templates installed in its isolated environment.
param([Parameter(Mandatory)][string]$OutputDirectory)

$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
$guides = "$PSScriptRoot/../docs/src/content"

function Get-GuideExample([string]$Page, [string]$Section, [string]$Language, [int]$Index = 0) {
    $markdown = (Get-Content -LiteralPath "$guides/$Page.md" -Raw).Replace("`r`n", "`n")
    $heading = "## $Section`n"
    $start = $markdown.IndexOf($heading, [StringComparison]::Ordinal)
    if ($start -lt 0) { throw "Missing $Section in $Page." }
    $body = ($markdown.Substring($start) -split '\n## ', 2)[0]
    $blocks = [regex]::Matches($body, '(?ms)^```' + $Language + '\n(.*?)^```$')
    if ($Index -ge $blocks.Count) { throw "Missing $Language block $Index in $Page / $Section." }
    return $blocks[$Index].Groups[1].Value
}

$counter = "$OutputDirectory/Counter"
dotnet new sharpite -n Counter --frontend razor -o $counter --no-update-check --no-restore
Set-Content "$counter/backend/Program.cs" (Get-GuideExample 'frontend/razor' 'Inject a C# service' 'csharp')
Set-Content "$counter/frontend/App.razor" (Get-GuideExample 'frontend/razor' 'Inject a C# service' 'razor')
dotnet build $counter -warnaserror

$app = "$OutputDirectory/MyApp"
dotnet new sharpite -n MyApp --frontend html -o $app --no-update-check --no-restore
$section = 'Make a round trip'
Set-Content "$app/backend/Program.cs" (Get-GuideExample 'frontend/bindings' $section 'csharp')
Set-Content "$app/backend/PageTools.cs" (Get-GuideExample 'frontend/bindings' $section 'csharp' 1)
Set-Content "$app/frontend/main.js" (Get-GuideExample 'frontend/bindings' $section 'js')
Set-Content "$app/frontend/index.html" (Get-GuideExample 'frontend/bindings' $section 'html')
dotnet build $app -warnaserror
node "$PSScriptRoot/../web/node_modules/typescript/bin/tsc" -p "$app/frontend/jsconfig.json"
Write-Host 'PASS: Interactive Razor and C# round-trip examples from the published guides.'
