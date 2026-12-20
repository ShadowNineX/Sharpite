$ErrorActionPreference = 'Stop'
$inputDirectory = 'C:\SharpiteInstallerInput'
$resultDirectory = 'C:\SharpiteInstallerResults'
if ($env:USERNAME -ne 'WDAGUtilityAccount' -or
    !(Test-Path -LiteralPath "$inputDirectory/cases.json" -PathType Leaf) -or
    !(Test-Path -LiteralPath $resultDirectory -PathType Container)) {
    throw 'Run this fixture through the disposable Windows Sandbox installer probe.'
}

function Invoke-InstallerProcess([string] $File, [string] $Arguments, [string] $Description) {
    $start = [Diagnostics.ProcessStartInfo]::new($File, $Arguments)
    $start.WorkingDirectory = Split-Path -Parent $File
    $start.UseShellExecute = $false
    $start.CreateNoWindow = $true
    $start.RedirectStandardOutput = $true
    $start.RedirectStandardError = $true
    $child = [Diagnostics.Process]::Start($start)
    try {
        $stdout = $child.StandardOutput.ReadToEndAsync()
        $stderr = $child.StandardError.ReadToEndAsync()
        if (!$child.WaitForExit(60000)) {
            $child.Kill()
            throw "$Description timed out."
        }
        if (![Threading.Tasks.Task]::WaitAll([Threading.Tasks.Task[]] @($stdout, $stderr), 5000)) {
            throw "$Description left its output streams open."
        }
        $output = $stdout.GetAwaiter().GetResult() + $stderr.GetAwaiter().GetResult()
        Add-Content -LiteralPath "$resultDirectory/probe.log" -Value "$Description ($($child.ExitCode))`n$output"
        if ($child.ExitCode -ne 0) { throw "$Description exited with code $($child.ExitCode)." }
        return $output
    } finally { $child.Dispose() }
}

function Install-Package($Case, [string] $Phase) {
    $package = Join-Path $inputDirectory $Case.$Phase
    if ($Case.format -eq 'msi') {
        $log = Join-Path $resultDirectory "$($Case.format)-$Phase.log"
        $null = Invoke-InstallerProcess "$env:SystemRoot/System32/msiexec.exe" "/i `"$package`" /qn /norestart /l*v `"$log`"" "$($Case.format) $Phase install"
    } else {
        $null = Invoke-InstallerProcess $package '/S' "$($Case.format) $Phase install"
    }
}

function Open-Command([string] $Path) {
    $key = Get-Item -LiteralPath "$Path/shell/open/command" -ErrorAction SilentlyContinue
    if ($key) { return $key.GetValue('') }
}

function Find-Association([string] $Classes, [string] $Extension, [string] $Expected) {
    $item = Get-Item -LiteralPath "$Classes/.$Extension" -ErrorAction SilentlyContinue
    if (!$item) { return $null }
    $openWith = Get-Item -LiteralPath "$Classes/.$Extension/OpenWithProgids" -ErrorAction SilentlyContinue
    $progIds = @($item.GetValue(''))
    if ($openWith) { $progIds += $openWith.GetValueNames() }
    foreach ($progId in $progIds) {
        if (![string]::IsNullOrWhiteSpace($progId) -and (Open-Command "$Classes/$progId") -eq $Expected) { return $progId }
    }
}

function Find-UninstallEntry([string] $Path, [string] $Name) {
    Get-ChildItem -LiteralPath $Path -ErrorAction SilentlyContinue |
        Get-ItemProperty | Where-Object DisplayName -eq $Name | Select-Object -First 1
}

function Test-Installer($Case) {
    $root = if ($Case.scope -eq 'perMachine') { 'HKLM:' } else { 'HKCU:' }
    $programs = if ($Case.scope -eq 'perMachine') { [Environment]::GetFolderPath('CommonPrograms') }
        else { [Environment]::GetFolderPath('Programs') }
    $classes = "$root/Software/Classes"
    $uninstall = "$root/Software/Microsoft/Windows/CurrentVersion/Uninstall"
    $protocol = "$classes/$($Case.schemes[0])"
    $extension = $Case.fileAssociations[0].extensions[0]
    Install-Package $Case 'first'
    $entry = Find-UninstallEntry $uninstall $Case.name
    if ($entry.Publisher -ne $Case.publisher -or $entry.DisplayVersion -ne '1.0.0') {
        throw "$($Case.format) is missing the expected installed version or publisher."
    }
    $link = Get-ChildItem -LiteralPath $programs -Filter "$($Case.name).lnk" -Recurse -File |
        Select-Object -First 1
    if (!$link) { throw "$($Case.format) did not create its Start menu shortcut." }
    if ($Case.format -eq 'msi' -and $Case.scope -eq 'perMachine') {
        # A per-machine MSI can advertise the Start menu link through Windows Installer.
        $target = Join-Path $entry.InstallLocation $Case.executable
    } else {
        $shell = New-Object -ComObject WScript.Shell
        $target = $shell.CreateShortcut($link.FullName).TargetPath
    }
    if (!(Test-Path -LiteralPath $target -PathType Leaf) -or (Split-Path -Leaf $target) -ne $Case.executable) {
        throw "$($Case.format) installed an invalid Start menu shortcut."
    }
    $appDirectory = Split-Path -Parent $target
    $command = '"' + $target + '" "%1"'
    if ((Open-Command $protocol) -ne $command -or !(Find-Association $classes $extension $command)) {
        throw "$($Case.format) did not register quoted deep link and file handlers."
    }
    if (!(Test-Path -LiteralPath "$appDirectory/only-first-version.txt")) {
        throw "$($Case.format) did not install the first package payload."
    }

    $keep = Join-Path $appDirectory 'app-owned-data.txt'
    Set-Content -LiteralPath $keep -Value 'preserve across upgrade and uninstall'
    Install-Package $Case 'second'
    $entry = Find-UninstallEntry $uninstall $Case.name
    if ($entry.DisplayVersion -ne '1.1.0' -or !(Test-Path -LiteralPath "$appDirectory/only-second-version.txt") -or
        (Test-Path -LiteralPath "$appDirectory/only-first-version.txt") -or !(Test-Path -LiteralPath $keep)) {
        throw "$($Case.format) did not replace obsolete files and preserve app data at the installed location."
    }
    $launchFailure = $null
    try {
        $smoke = Invoke-InstallerProcess $target '--smoke --no-tray' "$($Case.format) installed Sharpite app"
        if ($smoke -notmatch '(?m)^PASS: ') { throw "$($Case.format) installed app did not finish its WebView2 smoke." }
    } catch { $launchFailure = $_ }

    if ($Case.format -eq 'msi') {
        $package = Join-Path $inputDirectory $Case.second
        $log = Join-Path $resultDirectory "$($Case.format)-uninstall.log"
        $null = Invoke-InstallerProcess "$env:SystemRoot/System32/msiexec.exe" "/x `"$package`" /qn /norestart /l*v `"$log`"" "$($Case.format) uninstall"
    } else {
        $uninstaller = Join-Path $appDirectory 'uninstall.exe'
        if (!(Test-Path -LiteralPath $uninstaller -PathType Leaf)) { throw 'NSIS did not install its uninstaller.' }
        $null = Invoke-InstallerProcess $uninstaller '/S' "$($Case.format) uninstall"
    }
    $limit = [DateTime]::UtcNow.AddSeconds(20)
    while ((Test-Path -LiteralPath $target) -and [DateTime]::UtcNow -lt $limit) {
        Start-Sleep -Milliseconds 250
    }
    if ((Test-Path -LiteralPath $target) -or (Test-Path -LiteralPath $link.FullName) -or
        (Find-UninstallEntry $uninstall $Case.name) -or (Open-Command $protocol) -or
        (Find-Association $classes $extension $command) -or !(Test-Path -LiteralPath $keep)) {
        throw "$($Case.format) did not remove the package registration and files while preserving app data."
    }
    Add-Content -LiteralPath "$resultDirectory/probe.log" -Value "PASS: $($Case.format) install, registration, upgrade and removal."
    if ($launchFailure) { throw $launchFailure }
    Add-Content -LiteralPath "$resultDirectory/probe.log" -Value "PASS: $($Case.format) installed WebView2 first run."
}

try {
    $cases = Get-Content -LiteralPath "$inputDirectory/cases.json" -Raw | ConvertFrom-Json
    $failures = foreach ($case in $cases) {
        try { Test-Installer $case }
        catch {
            $_ | Out-String | Add-Content -LiteralPath "$resultDirectory/probe.log"
            "$($case.format): $_"
        }
    }
    $message = if ($failures) { 'FAIL: ' + ($failures -join ' | ') }
        else { 'PASS: NSIS and MSI install, Start menu and file registration, upgrade, WebView2 startup, and uninstall in Windows Sandbox.' }
} catch {
    $message = "FAIL: $_"
    $_ | Out-String | Add-Content -LiteralPath "$resultDirectory/probe.log"
}
Set-Content -LiteralPath "$resultDirectory/result.tmp" -Value $message -Encoding UTF8
Move-Item -LiteralPath "$resultDirectory/result.tmp" -Destination "$resultDirectory/result.txt"
