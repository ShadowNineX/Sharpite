#Requires -Version 7.3
[CmdletBinding()]
param(
    [Parameter(Mandatory)] [string] $PublishedDirectory,
    [ValidateSet('currentUser', 'perMachine')] [string] $Scope = 'currentUser',
    [switch] $WithSandbox,
    [string] $SandboxWebView2Runtime,
    [switch] $WithCiGuest
)

$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
if (!$IsWindows) { throw 'Windows installer verification requires Windows.' }
if ($WithSandbox -and $WithCiGuest) { throw 'Choose either Windows Sandbox or the disposable CI runner.' }
if ($SandboxWebView2Runtime -and !$WithSandbox) { throw 'The Fixed Version WebView2 Runtime requires -WithSandbox.' }
if ($WithCiGuest) {
    if ($env:GITHUB_ACTIONS -cne 'true' -or $env:SHARPITE_CI_RUNNER -cne 'github-hosted' -or
        $env:RUNNER_ENVIRONMENT -cne 'github-hosted' -or $env:RUNNER_OS -cne 'Windows' -or
        $env:GITHUB_REPOSITORY -cne 'ShadowNineX/Sharpite' -or $env:GITHUB_EVENT_NAME -cnotin 'push', 'workflow_dispatch') {
        throw 'CI installation requires a disposable GitHub-hosted Windows runner.'
    }
    $principal = [Security.Principal.WindowsPrincipal]::new([Security.Principal.WindowsIdentity]::GetCurrent())
    if (!$principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
        throw 'The disposable CI installer probe requires an elevated runner.'
    }
    if ([Environment]::Is64BitOperatingSystem -and ![Environment]::Is64BitProcess) {
        throw 'Run the CI installer probe in native 64-bit PowerShell.'
    }
}
foreach ($tool in 'makensis.exe', 'wix.exe') {
    if (!(Get-Command $tool -CommandType Application -ErrorAction SilentlyContinue)) {
        throw "Put $tool on PATH before running the installer probe."
    }
}

function Confirm-MsiPackage([string] $File, [string] $Log, [string] $InstallScope) {
    $PSNativeCommandUseErrorActionPreference = $false
    $messages = @(wix.exe msi validate $File 2>&1)
    $exitCode = $LASTEXITCODE
    $messages | Set-Content -LiteralPath $Log -Encoding utf8
    $expected = if ($InstallScope -eq 'currentUser') { @($messages -match 'warning WIX1076: ICE91:') } else { @() }
    if ($expected.Count -gt 0) { Write-Host "WiX reported $($expected.Count) fixed per-user folder warnings. See $Log." }
    $messages | Where-Object { $_ -notin $expected } | Write-Host
    if ($exitCode) { throw "WiX couldn't validate $File. See $Log." }
}

$root = (Resolve-Path "$PSScriptRoot/..").Path
$published = (Resolve-Path -LiteralPath $PublishedDirectory).Path
if ($WithCiGuest) {
    $artifactsRoot = (Resolve-Path -LiteralPath "$root/artifacts").Path
    if (!$published.StartsWith($artifactsRoot + [IO.Path]::DirectorySeparatorChar, [StringComparison]::OrdinalIgnoreCase)) {
        throw 'CI must use a published app under the workspace artifacts directory.'
    }
    $directory = Get-Item -LiteralPath $published -Force
    while ($directory.FullName -ine $root) {
        if ($directory.Attributes -band [IO.FileAttributes]::ReparsePoint) { throw 'CI publish paths cannot contain links or junctions.' }
        $directory = $directory.Parent
        if (!$directory) { throw 'CI publish path must be inside the workspace.' }
    }
    if (@(Get-ChildItem -LiteralPath $published -Force -Recurse | Where-Object {
        $_.Attributes -band [IO.FileAttributes]::ReparsePoint
    }).Count) { throw 'CI publish contents cannot contain links or junctions.' }
}
$executable = 'Sharpite.Demo.exe'
if (!(Test-Path -LiteralPath (Join-Path $published $executable) -PathType Leaf)) {
    throw 'Publish Sharpite.Demo for win-x86, win-x64 or win-arm64 before running the installer probe.'
}
$architecture = $null
if ($WithSandbox -or $WithCiGuest) {
    $stream = [IO.File]::OpenRead((Join-Path $published $executable))
    try {
        $pe = [Reflection.PortableExecutable.PEReader]::new($stream)
        try {
            $architecture = switch ($pe.PEHeaders.CoffHeader.Machine) {
                ([Reflection.PortableExecutable.Machine]::I386) { 'x86' }
                ([Reflection.PortableExecutable.Machine]::Amd64) { 'x64' }
                ([Reflection.PortableExecutable.Machine]::Arm64) { 'arm64' }
                default { throw 'Unsupported Windows apphost architecture.' }
            }
        } finally { $pe.Dispose() }
    } finally { $stream.Dispose() }
}
$nonce = [Guid]::NewGuid().ToString('N').Substring(0, 8)
$fixture = Join-Path $root "artifacts/windows-installer-$($Scope)-$nonce"
$inputDirectory = Join-Path $fixture 'input'
$resultDirectory = Join-Path $fixture 'results'
New-Item -ItemType Directory -Path $inputDirectory, $resultDirectory | Out-Null
$build = Join-Path $fixture 'cli'
Write-Host "[$([DateTime]::UtcNow.ToString('u'))] Starting CLI build."
dotnet build "$root/src/Sharpite.Cli/Sharpite.Cli.csproj" -c Release -o $build -p:UseSharedCompilation=false -v:q
Write-Host "[$([DateTime]::UtcNow.ToString('u'))] Finished CLI build."
$cli = Join-Path $build 'Sharpite.Cli.dll'
$payload = Join-Path $fixture 'payload'
New-Item -ItemType Directory -Path $payload | Out-Null
Get-ChildItem -LiteralPath $published | Copy-Item -Destination $payload -Recurse
$oldFile = Join-Path $payload 'only-first-version.txt'
$newFile = Join-Path $payload 'only-second-version.txt'
Set-Content -LiteralPath $oldFile -Value 'first'
$licenseFile = 'nsis license.txt'
[IO.File]::WriteAllText((Join-Path $fixture $licenseFile), "Sharpite installation and upgrade fixture`nConditions de l’essai`n", [Text.UTF8Encoding]::new($false))
$hookMarkerFile = "SharpiteInstallerHooks-$nonce.log"
$formats = foreach ($format in 'nsis', 'msi') {
    $ext = if ($format -eq 'nsis') { 'exe' } else { 'msi' }
    @{
        format = $format
        id = "org.sharpite.installer.$format.$nonce"
        name = "Sharpite $format installer $nonce"
        publisher = 'Sharpite Test Publisher'
        executable = $executable
        scope = $Scope
        startMenuFolder = if ($format -eq 'nsis') { 'Sharpite$Installer-' + $nonce } else { $null }
        hookMarkerFile = if ($format -eq 'nsis') { $hookMarkerFile } else { $null }
        architecture = $architecture
        upgradeCode = [Guid]::NewGuid().ToString()
        schemes = @("sharpite-$format-$nonce")
        fileAssociations = @(@{
            name = 'Sharpite installer probe document'
            mimeType = "application/vnd.sharpite.probe-$format-$nonce"
            extensions = @("sp$($format[0])$nonce")
        })
        first = "$format-first.$ext"
        second = "$format-second.$ext"
    }
}

foreach ($phase in @{ key = 'first'; version = '1.0.0' }, @{ key = 'second'; version = '1.1.0' }) {
    if ($phase.key -eq 'second') {
        Remove-Item -LiteralPath $oldFile
        Set-Content -LiteralPath $newFile -Value 'second'
    }
    $hookFile = Join-Path $fixture "nsis-hooks-$($phase.key).nsh"
    $hookMacros = foreach ($hook in 'preinstall', 'postinstall', 'preuninstall', 'postuninstall') {
        $macro = @'
!macro NSIS_HOOK___NAME__
  Push $0
  ClearErrors
  FileOpen $0 "$TEMP\__MARKER__" a
  IfErrors hook___HOOK___open_failed
  FileSeek $0 0 END
  IfErrors hook___HOOK___write_failed
  FileWrite $0 "nsis-__PHASE__-__HOOK__$\r$\n"
  IfErrors hook___HOOK___write_failed
  FileClose $0
  Pop $0
  Goto hook___HOOK___done
hook___HOOK___write_failed:
  FileClose $0
hook___HOOK___open_failed:
  Pop $0
  Abort
hook___HOOK___done:
!macroend
'@
        $macro.Replace('__NAME__', $hook.ToUpperInvariant()).Replace('__HOOK__', $hook).
            Replace('__MARKER__', $hookMarkerFile).Replace('__PHASE__', $phase.key)
    }
    Set-Content -LiteralPath $hookFile -Value $hookMacros -Encoding utf8NoBOM
    foreach ($case in $formats) {
        $manifest = $case.Clone()
        $manifest.Remove('format')
        $manifest.Remove('architecture')
        $manifest.Remove('startMenuFolder')
        $manifest.Remove('hookMarkerFile')
        $manifest.Remove('first')
        $manifest.Remove('second')
        $manifest.version = $phase.version
        if ($case.format -eq 'nsis') {
            $manifest.nsis = @{
                licenseFile = $licenseFile
                languages = @('English', 'French')
                displayLanguageSelector = $true
                startMenuFolder = $case.startMenuFolder
                installerHooks = (Split-Path -Leaf $hookFile)
            }
        }
        $manifestPath = Join-Path $fixture "$($case.format)-$($phase.key).json"
        $manifest | ConvertTo-Json -Depth 7 | Set-Content -LiteralPath $manifestPath -Encoding utf8
        $output = Join-Path $inputDirectory $case[$phase.key]
        Write-Host "[$([DateTime]::UtcNow.ToString('u'))] Starting $($case.format) $($phase.key) bundle."
        dotnet $cli bundle $case.format --input $payload --manifest $manifestPath --output $output
        Write-Host "[$([DateTime]::UtcNow.ToString('u'))] Finished $($case.format) $($phase.key) bundle."
        if (!(Test-Path -LiteralPath $output -PathType Leaf) -or (Get-Item -LiteralPath $output).Length -lt 1024) {
            throw "Installer output is missing or empty at $output."
        }
        if ($case.format -eq 'msi') {
            Write-Host "[$([DateTime]::UtcNow.ToString('u'))] Starting MSI $($phase.key) validation."
            Confirm-MsiPackage $output (Join-Path $resultDirectory "$($case.format)-$($phase.key)-validate.log") $Scope
            Write-Host "[$([DateTime]::UtcNow.ToString('u'))] Finished MSI $($phase.key) validation."
        } else {
            $metadata = [Diagnostics.FileVersionInfo]::GetVersionInfo($output)
            if ($metadata.ProductName -ne $case.name -or $metadata.CompanyName -ne $case.publisher -or
                $metadata.ProductVersion -ne $phase.version) {
                throw "NSIS product metadata does not match the manifest for $output."
            }
        }
    }
}
Write-Host "PASS: built and checked two NSIS packages with a license page and language chooser, and two MSI packages from the $Scope app publish at $fixture."
if (!$WithSandbox -and !$WithCiGuest) { return }

ConvertTo-Json -InputObject @($formats) -Depth 7 |
    Set-Content -LiteralPath "$inputDirectory/cases.json" -Encoding utf8BOM
if ($WithCiGuest) {
    $start = [Diagnostics.ProcessStartInfo]::new((Get-Process -Id $PID).Path)
    $start.UseShellExecute = $false
    foreach ($argument in '-NoProfile', '-NonInteractive', '-File', "$PSScriptRoot/windows-installer-guest.ps1", '-CiInputDirectory', $inputDirectory, '-CiResultDirectory', $resultDirectory) {
        $start.ArgumentList.Add($argument)
    }
    Write-Host "[$([DateTime]::UtcNow.ToString('u'))] Starting disposable CI installer guest (six-minute deadline)."
    $guest = [Diagnostics.Process]::Start($start)
    try {
        if (!$guest.WaitForExit(360000)) {
            try { $guest.Kill($true) } catch { Write-Warning "Could not terminate the guest process tree: $($_.Exception.Message)" }
            if (!$guest.WaitForExit(5000)) { Write-Warning 'Guest process did not exit within five seconds after termination.' }
            throw "Disposable CI installer guest timed out after six minutes. Check phase markers in $resultDirectory/probe.log and installer logs there. Runner teardown is required for any remaining installer service work."
        }
        if ($guest.ExitCode -ne 0) { throw "Disposable CI installer guest exited with code $($guest.ExitCode). Check $resultDirectory." }
    } finally { $guest.Dispose() }
    Write-Host "[$([DateTime]::UtcNow.ToString('u'))] Finished disposable CI installer guest."
    $report = Get-Content -LiteralPath "$resultDirectory/result.txt" -Raw
    Write-Host $report
    if ($report -notmatch '^PASS:') {
        # Show MSI action failures without dumping the installer's environment or properties.
        Get-ChildItem -LiteralPath $resultDirectory -Filter 'msi-*.log' -File | ForEach-Object {
            Select-String -LiteralPath $_.FullName -Pattern '^Action ended .+ Return value 3\.' | Select-Object -First 5 -ExpandProperty Line
        }
        throw "Disposable CI installer probe failed. Check $resultDirectory."
    }
    Write-Host 'PASS: NSIS setup, upgrade and removal completed with /S with a license page and language chooser configured.'
    return
}

$wsb = (Get-Command wsb.exe -CommandType Application).Source
Copy-Item -LiteralPath "$PSScriptRoot/windows-installer-guest.ps1" -Destination $inputDirectory
if ($SandboxWebView2Runtime) {
    . "$PSScriptRoot/windows-sandbox-webview2.ps1"
    Publish-SandboxWebView2 $SandboxWebView2Runtime $inputDirectory
}
$inputXml = [Security.SecurityElement]::Escape($inputDirectory)
$resultXml = [Security.SecurityElement]::Escape($resultDirectory)
$config = @"
<Configuration>
  <Networking>Disable</Networking>
  <ClipboardRedirection>Disable</ClipboardRedirection>
  <MappedFolders>
    <MappedFolder><HostFolder>$inputXml</HostFolder><SandboxFolder>C:\SharpiteInstallerInput</SandboxFolder><ReadOnly>true</ReadOnly></MappedFolder>
    <MappedFolder><HostFolder>$resultXml</HostFolder><SandboxFolder>C:\SharpiteInstallerResults</SandboxFolder><ReadOnly>false</ReadOnly></MappedFolder>
  </MappedFolders>
  <LogonCommand><Command>powershell.exe -NoProfile -ExecutionPolicy RemoteSigned -File C:\SharpiteInstallerInput\windows-installer-guest.ps1</Command></LogonCommand>
</Configuration>
"@
$id = [Guid]::NewGuid().ToString()
$started = $false
try {
    & $wsb start --id $id --config $config --raw
    $started = $true
    & $wsb connect --id $id --raw
    $deadline = [DateTime]::UtcNow.AddMinutes(9)
    $result = Join-Path $resultDirectory 'result.txt'
    while (!(Test-Path -LiteralPath $result -PathType Leaf) -and [DateTime]::UtcNow -lt $deadline) {
        Start-Sleep -Seconds 2
    }
    if (!(Test-Path -LiteralPath $result -PathType Leaf)) { throw "The Sandbox installer probe did not finish. Check $resultDirectory." }
    $report = Get-Content -LiteralPath $result -Raw
    Write-Host $report
    if ($report -notmatch '^PASS:') { throw "Windows Sandbox installer probe failed. Check $resultDirectory." }
    Write-Host 'PASS: NSIS setup, upgrade and removal completed with /S with a license page and language chooser configured.'
} finally {
    if ($started) { & $wsb stop --id $id --raw }
}
