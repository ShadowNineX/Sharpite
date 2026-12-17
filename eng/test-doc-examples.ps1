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
Set-Content "$app/backend/Profiles.cs" (Get-GuideExample 'frontend/bindings' 'Handle a declared error' 'csharp')
Set-Content "$app/frontend/main.js" (Get-GuideExample 'frontend/bindings' $section 'js')
Set-Content "$app/frontend/index.html" (Get-GuideExample 'frontend/bindings' $section 'html')
dotnet build $app -warnaserror
node "$PSScriptRoot/../web/node_modules/typescript/bin/tsc" -p "$app/frontend/jsconfig.json"
$windows = "$OutputDirectory/WindowsExample"
dotnet new sharpite -n WindowsExample --frontend html -o $windows --no-update-check --no-restore
Set-Content "$windows/backend/Program.cs" (Get-GuideExample 'desktop/desktop-api' 'Multiple windows' 'csharp')
Set-Content "$windows/backend/Commands.cs" @"
using Sharpite;
internal static class Commands
{
    internal static async Task Import(SharpiteApp app)
    {
$(Get-GuideExample 'desktop/desktop-api' 'File pickers' 'csharp')
    }
    internal static void Settings(SharpiteApp app)
    {
$(Get-GuideExample 'desktop/desktop-api' 'Multiple windows' 'csharp' 1)
    }
}
"@
dotnet build $windows -warnaserror
Write-Host 'PASS: Razor, round-trip bindings, declared errors, multiple windows and file picker examples.'
