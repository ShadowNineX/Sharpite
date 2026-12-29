#Requires -Version 7.3
[CmdletBinding()]
param(
    [Parameter(Mandatory)] [string] $Cli,
    [Parameter(Mandatory)] [string] $AppHost,
    [ValidateSet('x86','x64','arm64')] [Parameter(Mandatory)] [string] $Architecture,
    [Parameter(Mandatory)] [string] $WorkDirectory
)

$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
if (!$IsWindows -or !(Get-Command wix -CommandType Application -ErrorAction SilentlyContinue)) {
    throw 'Windows Installer and WiX are required for MSI database qualification.'
}
$cliPath = (Resolve-Path -LiteralPath $Cli).Path
$source = (Resolve-Path -LiteralPath $AppHost).Path
$root = (Resolve-Path "$PSScriptRoot/..").Path
$nonce = [Guid]::NewGuid().ToString('N')
$fixture = Join-Path (Resolve-Path -LiteralPath $WorkDirectory).Path "msi-authoring-$Architecture-$nonce"
$inputs = Join-Path $fixture 'original inputs'
$publish = Join-Path $inputs 'publish'
New-Item -ItemType Directory -Path "$publish/nested" -Force | Out-Null
Copy-Item -LiteralPath $source -Destination "$publish/App.exe"
Copy-Item -LiteralPath $source -Destination "$inputs/FixturePrerequisite.exe" # Inert prerequisite. Never executed.
Copy-Item -LiteralPath "$root/src/Sharpite.Build/sharpite.ico" -Destination "$inputs/Fixture.ico"
Set-Content -LiteralPath "$publish/nested/payload file.txt" -Value 'original payload' -NoNewline
$manifestPath = Join-Path $inputs 'package.json'
@{
    id = "org.sharpite.msi.authoring.$nonce"
    name = 'Sharpite authoring fixture'
    publisher = 'Sharpite fixture'
    version = '1.2.3'
    executable = 'App.exe'
    scope = 'currentUser'
    upgradeCode = [Guid]::NewGuid()
    icon = 'Fixture.ico'
    webView2 = @{
        mode = 'embeddedBootstrapper'
        installer = 'FixturePrerequisite.exe'
        sha256 = (Get-FileHash -LiteralPath "$inputs/FixturePrerequisite.exe").Hash
    }
    msi = @{ culture = 'fr-FR'; messages = @{ currentUserOnly = 'Installation pour cet utilisateur uniquement.' } }
} | ConvertTo-Json -Depth 6 | Set-Content -LiteralPath $manifestPath -Encoding utf8

function Assert-Rejection([string[]] $Flags, [string] $Message) {
    $PSNativeCommandUseErrorActionPreference = $false
    $result = dotnet $cliPath bundle msi --input $publish --manifest $manifestPath @Flags 2>&1 | Out-String
    if ($LASTEXITCODE -eq 0 -or !$result.Contains($Message)) { throw "Expected authoring rejection: $Message" }
}

$original = Join-Path $fixture 'standard.msi'
$export = Join-Path $fixture 'authoring'
$relocated = Join-Path $fixture 'relocated authoring'
Assert-Rejection @('--emit-authoring', "$publish/inside") 'outside the input directory'
Assert-Rejection @('--emit-authoring', $export, '--output', $original) 'without --output or --accept-wix-eula'
dotnet $cliPath bundle msi --input $publish --manifest $manifestPath --output $original
dotnet $cliPath bundle msi --input $publish --manifest $manifestPath --emit-authoring $export
Assert-Rejection @('--emit-authoring', $export) 'destination already exists'

$plan = Get-Content -LiteralPath "$export/build.json" -Raw | ConvertFrom-Json
$expected = @('build','package.wxs','-arch',$Architecture,'-bindpath','.','-intermediatefolder','obj','-pdbtype','none','-o','package.msi')
if ($plan.schemaVersion -ne 1 -or $plan.architecture -ne $Architecture -or $plan.executable -cne 'wix' -or
    $plan.workingDirectory -cne '.' -or $plan.wixMinimumMajorVersion -ne 5 -or
    ($plan.arguments -join '|') -cne ($expected -join '|')) { throw 'Unexpected WiX build plan.' }
$actual = @(Get-ChildItem -LiteralPath $export -File -Recurse | ForEach-Object {
    [IO.Path]::GetRelativePath($export, $_.FullName).Replace('\','/')
})
if (Compare-Object @($plan.files) $actual -CaseSensitive) { throw 'The authoring inventory differs from the exported tree.' }

[xml]$wxs = Get-Content -LiteralPath "$export/package.wxs" -Raw
foreach ($attr in $wxs.SelectNodes('//@Source | //@SourceFile')) {
    $path = $attr.Value
    if ([IO.Path]::IsPathRooted($path) -or $path -match '(^|[\\/])\.\.([\\/]|$)' -or
        !(Test-Path -LiteralPath (Join-Path $export $path) -PathType Leaf)) { throw "Invalid staged source: $path" }
}
foreach ($pair in @(
    @("$publish/App.exe","$export/payload/App.exe"),
    @("$publish/nested/payload file.txt","$export/payload/nested/payload file.txt"),
    @("$inputs/Fixture.ico","$export/product.ico"),
    @("$inputs/FixturePrerequisite.exe","$export/webview2-evergreen.exe")
)) {
    if ((Get-FileHash -LiteralPath $pair[0]).Hash -cne (Get-FileHash -LiteralPath $pair[1]).Hash) {
        throw 'A staged resource differs from its original bytes.'
    }
}
Move-Item -LiteralPath $export -Destination $relocated
Move-Item -LiteralPath $inputs -Destination (Join-Path $fixture 'hidden inputs')

$wix = (Get-Command wix -CommandType Application).Source
Push-Location -LiteralPath $relocated
try {
    $arguments = @($plan.arguments)
    & $wix @arguments
    $ns = $wxs.DocumentElement.NamespaceURI
    $manager = [Xml.XmlNamespaceManager]::new($wxs.NameTable)
    $manager.AddNamespace('w', $ns)
    $feature = $wxs.SelectSingleNode('/w:Wix/w:Package/w:Feature[@Id="Application"]', $manager)
    $reference = $wxs.CreateElement('ComponentGroupRef', $ns)
    $reference.SetAttribute('Id', 'FixtureExtraGroup')
    [void]$feature.AppendChild($reference)
    $wxs.Save((Join-Path $relocated 'customized.wxs'))
    Set-Content -LiteralPath "$relocated/extra.txt" -Value 'trusted author-added payload' -NoNewline
    $componentId = [Guid]::NewGuid()
    Set-Content -LiteralPath "$relocated/fragment.wxs" @"
<Wix xmlns="$ns">
  <Fragment>
    <ComponentGroup Id="FixtureExtraGroup" Directory="INSTALLFOLDER">
      <Component Id="FixtureExtraComponent" Guid="$componentId">
        <File Id="FixtureExtraFile" Name="extra.txt" Source="extra.txt" KeyPath="no" />
        <RegistryValue Root="HKCU" Key="Software\Sharpite\AuthoringFixture\$nonce" Name="Extra" Value="1" Type="integer" KeyPath="yes" />
      </Component>
    </ComponentGroup>
  </Fragment>
</Wix>
"@
    & $wix build customized.wxs fragment.wxs -arch $Architecture -bindpath . -intermediatefolder custom-obj -pdbtype none -o custom.msi
} finally { Pop-Location }

function Read-MsiRows($Database, [string] $Query, [int] $Columns) {
    $view = $Database.OpenView($Query)
    try {
        [void]$view.Execute()
        while ($record = $view.Fetch()) {
            try {
                $fields = for ($i = 1; $i -le $Columns; $i++) { $record.StringData($i) }
                $fields | ConvertTo-Json -Compress -AsArray
            } finally { [void][Runtime.InteropServices.Marshal]::ReleaseComObject($record) }
        }
    } finally {
        [void]$view.Close()
        [void][Runtime.InteropServices.Marshal]::ReleaseComObject($view)
    }
}

$installer = New-Object -ComObject WindowsInstaller.Installer
$databases = @()
try {
    foreach ($path in $original, "$relocated/package.msi", "$relocated/custom.msi") {
        $databases += $installer.OpenDatabase($path, 0) # MSIDBOPEN_READONLY
    }
    foreach ($table in @(
        @('SELECT `Property`,`Value` FROM `Property`',2),
        @('SELECT `Component`,`ComponentId`,`Directory_`,`Attributes`,`KeyPath` FROM `Component`',5),
        @('SELECT `UpgradeCode`,`VersionMin`,`VersionMax`,`Language`,`Attributes`,`ActionProperty` FROM `Upgrade`',6),
        @('SELECT `Condition`,`Description` FROM `LaunchCondition`',2),
        @('SELECT `Action`,`Type`,`Source`,`Target` FROM `CustomAction`',4),
        @('SELECT `Action`,`Condition`,`Sequence` FROM `InstallExecuteSequence`',3),
        @('SELECT `File`,`FileName`,`FileSize`,`Attributes` FROM `File`',4),
        @('SELECT `Feature_`,`Component_` FROM `FeatureComponents`',2)
    )) {
        $left = @(Read-MsiRows $databases[0] $table[0] $table[1])
        $right = @(Read-MsiRows $databases[1] $table[0] $table[1])
        if (Compare-Object $left $right -CaseSensitive) { throw "The relocated original differs from the standard MSI: $($table[0])" }
    }
    if (!(Read-MsiRows $databases[2] 'SELECT `File` FROM `File` WHERE `File` = ''FixtureExtraFile''' 1) -or
        !(Read-MsiRows $databases[2] 'SELECT `Component_` FROM `FeatureComponents` WHERE `Feature_` = ''Application'' AND `Component_` = ''FixtureExtraComponent''' 1)) {
        throw 'The manually authored fragment was not linked to the application feature.'
    }
    Write-Output "PASS: Win-$Architecture authoring export relocated, rebuilt equivalently, and linked an app-authored fragment"
} finally {
    foreach ($database in $databases) { [void][Runtime.InteropServices.Marshal]::ReleaseComObject($database) }
    [void][Runtime.InteropServices.Marshal]::ReleaseComObject($installer)
}
