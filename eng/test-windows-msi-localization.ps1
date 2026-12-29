#Requires -Version 7.3
[CmdletBinding()]
param(
    [Parameter(Mandatory)] [string] $Cli,
    [Parameter(Mandatory)] [string] $AppHost,
    [ValidateSet('x86','x64','arm64')] [Parameter(Mandatory)] [string] $Architecture,
    [Parameter(Mandatory)] [string] $WorkDirectory,
    [switch] $WithRuntimeFloor
)

$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
if (!$IsWindows -or !(Get-Command wix -CommandType Application -ErrorAction SilentlyContinue)) {
    throw 'Windows Installer and WiX are required for MSI database qualification.'
}
$cliPath = (Resolve-Path -LiteralPath $Cli).Path
$source = (Resolve-Path -LiteralPath $AppHost).Path
$fixture = Join-Path (Resolve-Path -LiteralPath $WorkDirectory).Path "locale-$Architecture"
$payload = Join-Path $fixture 'payload'
New-Item -ItemType Directory -Path $fixture | Out-Null
New-Item -ItemType Directory -Path $payload | Out-Null
Copy-Item -LiteralPath $source -Destination "$payload/App.exe"
$upgradeCode = [Guid]::NewGuid()
$installer = New-Object -ComObject WindowsInstaller.Installer

function Read-MsiRows($Database, [string] $Query, [string[]] $Fields) {
    $view = $Database.OpenView($Query)
    try {
        [void]$view.Execute()
        while ($record = $view.Fetch()) {
            try {
                $row = @{}
                for ($i = 0; $i -lt $Fields.Count; $i++) { $row[$Fields[$i]] = $record.StringData($i + 1) }
                $row
            } finally { [void][Runtime.InteropServices.Marshal]::ReleaseComObject($record) }
        }
    } finally {
        [void]$view.Close()
        [void][Runtime.InteropServices.Marshal]::ReleaseComObject($view)
    }
}

function Read-Package([string] $Path) {
    $database = $installer.OpenDatabase($Path, 0) # MSIDBOPEN_READONLY
    try {
        $properties = @{}
        foreach ($row in Read-MsiRows $database 'SELECT `Property`,`Value` FROM `Property`' @('Property','Value')) {
            $properties[$row.Property] = $row.Value
        }
        $summary = $database.SummaryInformation(0)
        try { $template = $summary.Property(7) }
        finally { [void][Runtime.InteropServices.Marshal]::ReleaseComObject($summary) }
        @{
            Properties = $properties
            Template = $template
            Conditions = @(Read-MsiRows $database 'SELECT `Condition`,`Description` FROM `LaunchCondition`' @('Condition','Description'))
            Upgrades = @(Read-MsiRows $database 'SELECT `UpgradeCode`,`VersionMin`,`VersionMax`,`Language`,`Attributes`,`ActionProperty` FROM `Upgrade`' @('UpgradeCode','VersionMin','VersionMax','Language','Attributes','ActionProperty'))
            Components = @(Read-MsiRows $database 'SELECT `ComponentId` FROM `Component`' @('ComponentId') | ForEach-Object { $_.ComponentId } | Sort-Object)
            Actions = @(Read-MsiRows $database 'SELECT `Action`,`Target` FROM `CustomAction`' @('Action','Target'))
        }
    } finally { [void][Runtime.InteropServices.Marshal]::ReleaseComObject($database) }
}

function Build-Package([string] $Label, $Msi, [string] $Scope = 'currentUser', [string] $Version = '1.2.3') {
    $manifest = @{
        id = 'org.sharpite.msi-localization-fixture'
        name = 'Locale Fixture'
        publisher = 'Sharpite Fixture'
        version = $Version
        executable = 'App.exe'
        scope = $Scope
        upgradeCode = $upgradeCode
    }
    if ($Msi) { $manifest.msi = $Msi }
    if ($WithRuntimeFloor) { $manifest.webView2 = @{ minimumVersion = '162.0.4821.3' } }
    $manifestPath = Join-Path $fixture "$Label.json"
    $packagePath = Join-Path $fixture "$Label.msi"
    $manifest | ConvertTo-Json -Depth 6 | Set-Content -LiteralPath $manifestPath -Encoding utf8
    dotnet $cliPath bundle msi --input $payload --manifest $manifestPath --output $packagePath | Out-Host
    Read-Package $packagePath
}

function Assert-Package($Package, [string] $Language, [string] $Version = '1.2.3') {
    $platform = @{ x86 = 'Intel'; x64 = 'x64'; arm64 = 'Arm64' }[$Architecture]
    if ($Package.Template -ne "$platform;$Language" -or $Package.Properties.ProductLanguage -cne $Language -or
        [Guid]$Package.Properties.UpgradeCode -ne $upgradeCode) { throw 'MSI language, architecture or upgrade identity differs.' }
    $same = @($Package.Upgrades | Where-Object ActionProperty -eq SHARPITESAMEVERSIONOTHERLANGUAGE)
    if ($same.Count -ne 1 -or $same[0].VersionMin -cne $Version -or $same[0].VersionMax -cne $Version -or
        $same[0].Language -cne $Language -or [int]$same[0].Attributes -ne 0x702 -or
        !($Package.Conditions | Where-Object Condition -eq 'Installed OR NOT SHARPITESAMEVERSIONOTHERLANGUAGE')) {
        throw 'Same-version other-language guard differs.'
    }
    $major = @($Package.Upgrades | Where-Object ActionProperty -ne SHARPITESAMEVERSIONOTHERLANGUAGE)
    if ($major.Count -ne 2 -or ($major | Where-Object { $_.Language -or [Guid]$_.UpgradeCode -ne $upgradeCode })) {
        throw 'Cross-language upgrade or downgrade detection differs.'
    }
    $older = @($major | Where-Object VersionMax -eq $Version)
    $newer = @($major | Where-Object VersionMin -eq $Version)
    if ($older.Count -ne 1 -or $older[0].VersionMin -or ([int]$older[0].Attributes -band 0x202) -or
        $newer.Count -ne 1 -or $newer[0].VersionMax -or ([int]$newer[0].Attributes -band 0x102) -ne 2) {
        throw 'Major upgrade or downgrade version boundaries differ.'
    }
}

function Assert-RejectedManifest([string] $Label, $Msi, [string] $ExpectedError) {
    $manifestPath = Join-Path $fixture "$Label.json"
    $packagePath = Join-Path $fixture "$Label.msi"
    @{
        id = 'org.sharpite.msi-localization-fixture'
        name = 'Locale Fixture'
        publisher = 'Sharpite Fixture'
        version = '1.2.3'
        executable = 'App.exe'
        upgradeCode = $upgradeCode
        msi = $Msi
    } | ConvertTo-Json -Depth 6 | Set-Content -LiteralPath $manifestPath -Encoding utf8
    $PSNativeCommandUseErrorActionPreference = $false
    $output = dotnet $cliPath bundle msi --input $payload --manifest $manifestPath --output $packagePath 2>&1 | Out-String
    if ($LASTEXITCODE -eq 0 -or (Test-Path -LiteralPath $packagePath) -or !$output.Contains($ExpectedError)) {
        throw "Unexpected package result for invalid localization $Label."
    }
}

try {
    $messages = @{
        downgrade = '新しい {productName} がインストール済みです。'
        currentUserOnly = '現在のユーザーのみ。 & [Owner] !(loc.NoSuchEntry) $(var.Nope)'
        allUsersOnly = 'すべてのユーザーのみ。'
        webView2Required = 'WebView2 {minimumVersion} 以降が必要です。'
        sameVersionOtherLanguage = '別の言語の {productName} がインストール済みです。'
    }
    $default = Build-Package 'default' $null
    $english = Build-Package 'english' @{ culture = 'en-us' }
    $japanese = Build-Package 'japanese' @{ culture = 'ja-jp'; messages = $messages }
    $japaneseAgain = Build-Package 'japanese-again' @{ culture = 'ja-JP'; messages = $messages }
    $machine = Build-Package 'machine' @{ culture = 'ja-JP'; messages = $messages } 'perMachine'
    $next = Build-Package 'next' @{ culture = 'fr-FR' } 'currentUser' '1.2.4'
    Assert-Package $default '1033'
    Assert-Package $english '1033'
    Assert-Package $japanese '1041'
    Assert-Package $machine '1041'
    Assert-Package $next '1036' '1.2.4'

    $scopeKey = if ($Architecture -eq 'x86') { 'currentUser/x86/' } else { 'currentUser/' }
    $oldBytes = [Security.Cryptography.SHA256]::HashData([Text.Encoding]::UTF8.GetBytes("$($upgradeCode.ToString('N'))/${scopeKey}product/1.2.3"))
    $oldBytes[6] = ($oldBytes[6] -band 15) -bor 128
    $oldBytes[8] = ($oldBytes[8] -band 63) -bor 128
    $oldCode = [Guid]::ParseExact([Convert]::ToHexString([byte[]]$oldBytes[0..15]), 'N')
    if ([Guid]$default.Properties.ProductCode -ne $oldCode -or $english.Properties.ProductCode -cne $default.Properties.ProductCode -or
        $japanese.Properties.ProductCode -ceq $default.Properties.ProductCode -or
        $japaneseAgain.Properties.ProductCode -cne $japanese.Properties.ProductCode -or
        $machine.Properties.ProductCode -ceq $japanese.Properties.ProductCode -or
        $next.Properties.ProductCode -ceq $japanese.Properties.ProductCode -or
        (Compare-Object $japanese.Components $default.Components) -or (Compare-Object $next.Components $default.Components)) {
        throw 'Localized maintenance, upgrade identity, or component identity differs.'
    }
    $literalScope = '現在のユーザーのみ。 & [\[]Owner[\]] !(loc.NoSuchEntry) $(var.Nope)'
    if ($japanese.Properties.ContainsKey('ALLUSERS') -or $machine.Properties.ALLUSERS -cne '1' -or
        $literalScope -cnotin $japanese.Conditions.Description -or $messages.allUsersOnly -cnotin $machine.Conditions.Description -or
        $messages.downgrade.Replace('{productName}', '[ProductName]') -cnotin $japanese.Conditions.Description -or
        $messages.sameVersionOtherLanguage.Replace('{productName}', '[ProductName]') -cnotin $japanese.Conditions.Description) {
        throw 'The localized MSI lost a scope boundary or translated launch message.'
    }
    if ($WithRuntimeFloor) {
        $runtime = @($japanese.Actions | Where-Object Action -eq RequireWebView2Minimum)
        if ($runtime.Count -ne 1 -or $runtime[0].Target -cne $messages.webView2Required.Replace('{minimumVersion}', '162.0.4821.3')) {
            throw 'The localized minimum-runtime message differs.'
        }
    }
    Assert-RejectedManifest 'neutral' @{ culture = 'ja' } 'specific Windows culture'
    Assert-RejectedManifest 'unknown' @{ culture = 'zz-ZZ' } 'msi.culture'
    Assert-RejectedManifest 'multiline' @{ culture = 'ja-JP'; messages = @{ downgrade = "line$([char]10)break" } } 'msi.messages.downgrade'
    Write-Output "PASS: WiX MSI win-$Architecture culture, Unicode messages, cross-language upgrade rows and legacy ProductCode"
} finally { [void][Runtime.InteropServices.Marshal]::ReleaseComObject($installer) }
