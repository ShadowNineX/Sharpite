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

$greeter = "$OutputDirectory/GreeterExample"
dotnet new sharpite -n MyApp --frontend html -o $greeter --no-update-check --no-restore
Set-Content "$greeter/frontend/main.js" (Get-GuideExample 'getting-started/index' 'Follow the call' 'js')
dotnet build $greeter -warnaserror
node "$PSScriptRoot/../web/node_modules/typescript/bin/tsc" -p "$greeter/frontend/jsconfig.json"

# Convert the starter and check both the default and manually registered service.
$guide = 'getting-started/development'
$section = 'Register a service'
Set-Content "$greeter/backend/Greetings.cs" (Get-GuideExample $guide $section 'csharp' 1)
Set-Content "$greeter/frontend/main.js" (Get-GuideExample $guide $section 'js')
foreach ($program in 0, 2) {
    Set-Content "$greeter/backend/Program.cs" (Get-GuideExample $guide $section 'csharp' $program)
    dotnet build $greeter -warnaserror
    node "$PSScriptRoot/../web/node_modules/typescript/bin/tsc" -p "$greeter/frontend/jsconfig.json"
    if (Select-String -Quiet -LiteralPath "$greeter/obj/Sharpite/types/bindings.d.ts" -Pattern 'export function greet\(') {
        throw 'The service guide still exposes the standalone greet function.'
    }
}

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
Write-Host 'PASS: Razor, standalone and service bindings, round trips, declared errors, multiple windows and file picker examples.'

$starter = "$OutputDirectory/MyTeamStarter"
$supportDesk = "$OutputDirectory/SupportDesk"
dotnet new sharpite -n MyTeamStarter --frontend html --no-restore --no-update-check -o $starter
New-Item -ItemType Directory -Path "$starter/.template.config" | Out-Null
Set-Content "$starter/.template.config/template.json" (Get-GuideExample $guide 'Create a team starter' 'json')
dotnet new install $starter
dotnet new team-sharpite -n SupportDesk --dry-run --no-update-check -o $supportDesk
if (Test-Path "$supportDesk/SupportDesk.csproj") { throw 'Team template dry run wrote a project.' }
dotnet new team-sharpite -n SupportDesk --no-update-check -o $supportDesk
dotnet build $supportDesk -warnaserror
if (!(Test-Path "$supportDesk/SupportDesk.csproj") -or
    !(Select-String -Quiet -SimpleMatch 'namespace SupportDesk;' "$supportDesk/backend/Greetings.cs") -or
    !(Test-Path "$supportDesk/obj/Sharpite/types/bindings.d.ts")) {
    throw 'The team template did not rename the project and namespace or regenerate bindings.'
}
Write-Host 'PASS: team template installation, dry run, project and namespace replacement, and generated bindings.'

if ($IsWindows) {
    $sdkHost = (Get-Command dotnet.exe -CommandType Application | Select-Object -First 1).Source
    $originalPath = $env:PATH
    try {
        $env:PATH = "$env:SystemRoot/System32;$env:SystemRoot"
        & $sdkHost build $supportDesk --no-restore -warnaserror -p:UseSharedCompilation=false
    } finally { $env:PATH = $originalPath }
    Write-Host 'PASS: installed bindings and asset tooling used the SDK host without dotnet on PATH.'
}
