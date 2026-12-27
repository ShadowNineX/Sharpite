param([string] $CiInputDirectory, [string] $CiResultDirectory, [switch] $ShellHelper,
    [string] $ShellTarget, [string] $ShellProgId)
$ErrorActionPreference = 'Stop'
if ($CiInputDirectory -or $CiResultDirectory) {
    if (!$CiInputDirectory -or !$CiResultDirectory -or $env:GITHUB_ACTIONS -cne 'true' -or
        $env:SHARPITE_CI_RUNNER -cne 'github-hosted' -or $env:RUNNER_ENVIRONMENT -cne 'github-hosted' -or
        $env:RUNNER_OS -cne 'Windows' -or $env:OS -cne 'Windows_NT' -or
        $env:GITHUB_REPOSITORY -cne 'ShadowNineX/Sharpite' -or $env:GITHUB_EVENT_NAME -cnotin 'push', 'workflow_dispatch') {
        throw 'CI installation requires a disposable GitHub-hosted Windows runner.'
    }
    $principal = [Security.Principal.WindowsPrincipal]::new([Security.Principal.WindowsIdentity]::GetCurrent())
    if (!$principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) { throw 'CI installer probe requires elevation.' }
    $inputDirectory = (Resolve-Path -LiteralPath $CiInputDirectory).Path
    $resultDirectory = (Resolve-Path -LiteralPath $CiResultDirectory).Path
    $artifacts = (Resolve-Path -LiteralPath "$PSScriptRoot/../artifacts").Path
    $fixture = Split-Path -Parent $inputDirectory
    if ((Split-Path -Parent $fixture) -cne $artifacts -or (Split-Path -Leaf $inputDirectory) -cne 'input' -or
        $resultDirectory -cne (Join-Path $fixture 'results') -or
        (Split-Path -Leaf $fixture) -cnotmatch '^windows-installer-(currentUser|perMachine)-[0-9a-f]{8}$') {
        throw 'CI paths must identify a freshly generated installer fixture under artifacts.'
    }
    $fixtureScope = $Matches[1]
    $fixtureNonce = (Split-Path -Leaf $fixture).Split('-')[-1]
    foreach ($path in $artifacts, $fixture, $inputDirectory, $resultDirectory, (Join-Path $inputDirectory 'cases.json')) {
        if ((Get-Item -LiteralPath $path -Force).Attributes -band [IO.FileAttributes]::ReparsePoint) {
            throw 'CI fixture paths cannot contain links or junctions.'
        }
    }
    $environmentLabel = 'disposable GitHub-hosted runner'
} else {
    $inputDirectory = 'C:\SharpiteInstallerInput'
    $resultDirectory = 'C:\SharpiteInstallerResults'
    if ($env:USERNAME -ne 'WDAGUtilityAccount') {
        throw 'Run this fixture through the disposable Windows Sandbox installer probe.'
    }
    $environmentLabel = 'Windows Sandbox'
}
if (!(Test-Path -LiteralPath "$inputDirectory/cases.json" -PathType Leaf) -or
    !(Test-Path -LiteralPath $resultDirectory -PathType Container)) {
    throw 'Installer fixture input or result directory is missing.'
}

function Write-Phase([string] $Message) {
    $marker = "[$([DateTime]::UtcNow.ToString('u'))] $Message"
    Write-Host $marker
    Add-Content -LiteralPath "$resultDirectory/probe.log" -Value $marker
}

function Invoke-InstallerProcess([string] $File, [string] $Arguments, [string] $Description, [int] $TimeoutSeconds = 60) {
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
        if (!$child.WaitForExit($TimeoutSeconds * 1000)) {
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

function Invoke-ShellProbe([string] $Target, [string] $ProgId) {
    # ShellExecuteEx itself can block before returning a process handle. Isolate the
    # entire shell call in a bounded STA process, including COM/DDE activation.
    $hostPath = (Get-Process -Id $PID).Path
    $options = "-NoProfile -NonInteractive -STA -File `"$PSCommandPath`" -ShellHelper -ShellTarget `"$Target`""
    if ($ProgId) { $options += " -ShellProgId `"$ProgId`"" }
    if ($CiInputDirectory) { $options += " -CiInputDirectory `"$inputDirectory`" -CiResultDirectory `"$resultDirectory`"" }
    $null = Invoke-InstallerProcess $hostPath $options 'Shell activation helper' 75
}

function Invoke-MsiPackage([string] $Package, [string] $Action, [string] $Phase) {
    $logName = "msi-$Phase.log"
    $log = Join-Path $msiLogDirectory $logName
    $timeout = if ($CiInputDirectory) { 60 } else { 150 }
    try {
        $null = Invoke-InstallerProcess "$env:SystemRoot/System32/msiexec.exe" "$Action `"$Package`" /qn /norestart /l*v `"$log`"" "msi $Phase" $timeout
    } finally {
        if ($msiLogDirectory -ne $resultDirectory -and (Test-Path -LiteralPath $log -PathType Leaf)) {
            Copy-Item -LiteralPath $log -Destination (Join-Path $resultDirectory $logName)
        }
    }
}

function Install-Package($Case, [string] $Phase) {
    $package = Join-Path $packageDirectory $Case.$Phase
    if ($Case.format -eq 'msi') {
        Invoke-MsiPackage $package '/i' $Phase
    } else {
        $null = Invoke-InstallerProcess $package '/S' "$($Case.format) $Phase install"
    }
}

function Get-HookMarkerPath($Case) {
    if ($Case.format -ne 'nsis') { return $null }
    if ($Case.hookMarkerFile -cnotmatch '^SharpiteInstallerHooks-[0-9a-f]{8}\.log$') {
        throw 'Invalid NSIS hook marker filename.'
    }
    $marker = Join-Path ([IO.Path]::GetTempPath()) $Case.hookMarkerFile
    if (Test-Path -LiteralPath $marker) { throw 'The NSIS hook marker already exists.' }
    return $marker
}

function Assert-HookMarkers([string] $Marker, [string[]] $Expected, [string] $Phase) {
    if (!$Marker) { return }
    if (!(Test-Path -LiteralPath $Marker -PathType Leaf)) {
        throw "NSIS hook marker file was not created during $Phase."
    }
    $actual = @(Get-Content -LiteralPath $Marker)
    if (($actual -join "`n") -cne ($Expected -join "`n")) {
        throw "NSIS hook order during $Phase was '$($actual -join ',')', expected '$($Expected -join ',')'."
    }
}

function Open-Command([Microsoft.Win32.RegistryKey] $Root, [string] $Path) {
    $key = $Root.OpenSubKey("$Path\shell\open\command")
    if ($key) { try { return $key.GetValue('') } finally { $key.Dispose() } }
}

function Initialize-ShellProbe {
Add-Type -TypeDefinition @'
using System;
using System.Runtime.InteropServices;
using System.Text;
public sealed class SharpiteInstallerRegistration {
    [DllImport("msi.dll", CharSet = CharSet.Unicode)]
    private static extern uint MsiEnumRelatedProducts(string upgradeCode, uint reserved, uint index, StringBuilder productCode);
    [DllImport("msi.dll", CharSet = CharSet.Unicode)]
    private static extern uint MsiGetProductInfoEx(string code, string sid, uint context, string property, StringBuilder value, ref uint length);
    private static string Property(string code, string key) {
        var buffer = new StringBuilder(512);
        uint length = (uint)buffer.Capacity;
        // MSIINSTALLCONTEXT_USERUNMANAGED, restricted to the current user.
        uint result = MsiGetProductInfoEx(code, null, 2, key, buffer, ref length);
        if (result != 0) throw new InvalidOperationException("MSI " + key + " lookup failed with " + result);
        return buffer.ToString();
    }
    public string Publisher { get; private set; }
    public string DisplayVersion { get; private set; }
    public static SharpiteInstallerRegistration Find(string upgrade, string name) {
        var product = new StringBuilder(39);
        var guid = Guid.Parse(upgrade).ToString("B").ToUpperInvariant();
        uint result = MsiEnumRelatedProducts(guid, 0, 0, product);
        if (result == 259) return null;
        if (result != 0) throw new InvalidOperationException("MSI enumeration failed with " + result);
        var code = product.ToString();
        if (MsiEnumRelatedProducts(guid, 0, 1, product) != 259)
            throw new InvalidOperationException("Expected exactly one installed MSI version.");
        if (Property(code, "InstalledProductName") != name)
            throw new InvalidOperationException("Unexpected registered MSI name.");
        return new SharpiteInstallerRegistration { Publisher = Property(code, "Publisher"), DisplayVersion = Property(code, "VersionString") };
    }
}
public static class SharpiteInstallerShellProbe {
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct ShellExecuteInfo {
        public int cbSize; public uint fMask; public IntPtr hwnd;
        public string lpVerb; public string lpFile; public string lpParameters; public string lpDirectory;
        public int nShow; public IntPtr hInstApp; public IntPtr lpIDList; public string lpClass;
        public IntPtr hkeyClass; public uint dwHotKey; public IntPtr hIcon; public IntPtr hProcess;
    }
    [DllImport("shell32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool ShellExecuteEx(ref ShellExecuteInfo info);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern uint WaitForSingleObject(IntPtr handle, uint timeout);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool GetExitCodeProcess(IntPtr handle, out uint code);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool TerminateProcess(IntPtr handle, uint code);
    [DllImport("kernel32.dll")] private static extern bool CloseHandle(IntPtr handle);
    public static void Open(string target, string progId) {
        if (String.IsNullOrEmpty(progId)) progId = null;
        // NOCLOSEPROCESS + FLAG_NO_UI: do not hang on a shell error dialog in a headless runner.
        var info = new ShellExecuteInfo { cbSize = Marshal.SizeOf<ShellExecuteInfo>(), fMask = 0x440u | (progId == null ? 0u : 1u),
            lpVerb = "open", lpFile = target, lpClass = progId, nShow = 1 };
        if (!ShellExecuteEx(ref info)) throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
        if (info.hProcess == IntPtr.Zero) throw new InvalidOperationException("Shell did not return a process handle.");
        try {
            if (WaitForSingleObject(info.hProcess, 60000) != 0) {
                TerminateProcess(info.hProcess, 1);
                WaitForSingleObject(info.hProcess, 5000);
                throw new TimeoutException("Shell-launched application did not exit.");
            }
            uint code;
            if (!GetExitCodeProcess(info.hProcess, out code) || code != 0) throw new InvalidOperationException("Shell-launched application failed.");
        } finally { CloseHandle(info.hProcess); }
    }
}
'@
}

function Test-ShellActivation($Case, [string] $AppDirectory, [string] $ProgId) {
    $config = Join-Path $AppDirectory 'sharpite-installer-activation-probe.txt'
    if (Test-Path -LiteralPath $config) { throw 'Activation fixture file already exists.' }
    $result = Join-Path $resultDirectory 'activation.txt'
    if (Test-Path -LiteralPath $result) { throw 'Activation result already exists.' }
    @($Case.schemes[0], $Case.fileAssociations[0].extensions[0], $resultDirectory) |
        Set-Content -LiteralPath $config -Encoding UTF8
    try {
        $uri = "$($Case.schemes[0])://open/verify?message=hello%20world"
        Write-Phase "Starting $($Case.format) protocol activation."
        Invoke-ShellProbe $uri ''
        Write-Phase "Finished $($Case.format) protocol activation."
        if (!(Test-Path -LiteralPath $result) -or @((Get-Content -LiteralPath $result)).Count -ne 1 -or
            (Get-Content -LiteralPath $result -Raw).TrimEnd("`r", "`n") -cne $uri) {
            throw "$($Case.format) protocol launch did not reach the application."
        }
        Move-Item -LiteralPath $result -Destination (Join-Path $resultDirectory "$($Case.format)-protocol.txt")
        $document = Join-Path $resultDirectory "document with spaces.$($Case.fileAssociations[0].extensions[0])"
        Set-Content -LiteralPath $document -Value 'installer activation fixture' -Encoding UTF8
        Write-Phase "Starting $($Case.format) document activation."
        Invoke-ShellProbe $document $ProgId
        Write-Phase "Finished $($Case.format) document activation."
        if (!(Test-Path -LiteralPath $result) -or @((Get-Content -LiteralPath $result)).Count -ne 1 -or
            ![string]::Equals((Get-Content -LiteralPath $result -Raw).TrimEnd("`r", "`n"), $document, [StringComparison]::OrdinalIgnoreCase)) {
            throw "$($Case.format) document launch did not reach the application."
        }
        Move-Item -LiteralPath $result -Destination (Join-Path $resultDirectory "$($Case.format)-document.txt")
        Add-Content -LiteralPath "$resultDirectory/probe.log" -Value "PASS: $($Case.format) shell protocol and explicit file association delivery."
    } finally { Remove-Item -LiteralPath $config -ErrorAction SilentlyContinue }
}

function Find-Association([Microsoft.Win32.RegistryKey] $Root, [string] $Classes, [string] $Extension, [string] $Expected) {
    $item = $Root.OpenSubKey("$Classes\.$Extension")
    if (!$item) { return $null }
    try { $progIds = @($item.GetValue('')) } finally { $item.Dispose() }
    $openWith = $Root.OpenSubKey("$Classes\.$Extension\OpenWithProgids")
    if ($openWith) { try { $progIds += $openWith.GetValueNames() } finally { $openWith.Dispose() } }
    foreach ($progId in $progIds) {
        if (![string]::IsNullOrWhiteSpace($progId) -and (Open-Command $Root "$Classes\$progId") -eq $Expected) { return $progId }
    }
}

function Find-UninstallEntry([Microsoft.Win32.RegistryKey] $Root, [string] $Path, $Case) {
    # Windows Installer owns per-user product registration. A separate
    # HKCU uninstall key is not guaranteed for these products.
    if ($Case.format -eq 'msi' -and $Case.scope -eq 'currentUser') {
        return [SharpiteInstallerRegistration]::Find($Case.upgradeCode, $Case.name)
    }
    $entries = $Root.OpenSubKey($Path)
    if (!$entries) { return $null }
    try {
        foreach ($subkey in $entries.GetSubKeyNames()) {
            $entry = $entries.OpenSubKey($subkey)
            if (!$entry) { continue }
            try {
                if ($entry.GetValue('DisplayName') -eq $Case.name) {
                    return [pscustomobject]@{ Publisher = $entry.GetValue('Publisher'); DisplayVersion = $entry.GetValue('DisplayVersion')
                        InstallLocation = $entry.GetValue('InstallLocation') }
                }
            } finally { $entry.Dispose() }
        }
    } finally { $entries.Dispose() }
}

function Test-Installer($Case) {
    $hive = if ($Case.scope -eq 'perMachine') { [Microsoft.Win32.RegistryHive]::LocalMachine } else { [Microsoft.Win32.RegistryHive]::CurrentUser }
    $view = if ($Case.architecture -eq 'x86') { [Microsoft.Win32.RegistryView]::Registry32 } else { [Microsoft.Win32.RegistryView]::Registry64 }
    $root = [Microsoft.Win32.RegistryKey]::OpenBaseKey($hive, $view)
    try {
    $programs = if ($Case.scope -eq 'perMachine') { [Environment]::GetFolderPath('CommonPrograms') }
        else { [Environment]::GetFolderPath('Programs') }
    $classes = 'Software\Classes'
    $uninstall = 'Software\Microsoft\Windows\CurrentVersion\Uninstall'
    $protocol = "$classes\$($Case.schemes[0])"
    $extension = $Case.fileAssociations[0].extensions[0]
    $hookMarker = Get-HookMarkerPath $Case
    $firstHooks = @('nsis-first-preinstall', 'nsis-first-postinstall')
    $upgradeHooks = $firstHooks + @('nsis-second-preinstall', 'nsis-first-preuninstall',
        'nsis-first-postuninstall', 'nsis-second-postinstall')
    $finalHooks = $upgradeHooks + @('nsis-second-preuninstall', 'nsis-second-postuninstall')
    Write-Phase "Starting $($Case.format) first install."
    Install-Package $Case 'first'
    Write-Phase "Finished $($Case.format) first install; checking registration."
    Assert-HookMarkers $hookMarker $firstHooks 'fresh install'
    $entry = Find-UninstallEntry $root $uninstall $Case
    if (!$entry) { throw "$($Case.format) uninstall entry was not found in $hive $view." }
    if ($entry.Publisher -ne $Case.publisher -or $entry.DisplayVersion -ne '1.0.0') {
        throw "$($Case.format) registration has publisher '$($entry.Publisher)' and version '$($entry.DisplayVersion)'."
    }
    $link = Get-ChildItem -LiteralPath $programs -Filter "$($Case.name).lnk" -Recurse -File |
        Select-Object -First 1
    if (!$link) { throw "$($Case.format) did not create its Start menu shortcut." }
    $expectedLinkDirectory = if ($Case.format -eq 'nsis') { Join-Path $programs $Case.startMenuFolder } else { $programs }
    if ($link.DirectoryName -ine $expectedLinkDirectory) {
        throw "$($Case.format) placed its Start menu shortcut in '$($link.DirectoryName)' instead of '$expectedLinkDirectory'."
    }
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
    if ($Case.scope -eq 'perMachine') {
        $folder = if ($Case.architecture -eq 'x86') { [Environment]::GetFolderPath('ProgramFilesX86') }
            else { [Environment]::GetFolderPath('ProgramFiles') }
        if (!$folder) { $folder = [Environment]::GetFolderPath('ProgramFiles') }
        if ($appDirectory -ine (Join-Path $folder $Case.id)) { throw "$($Case.format) installed to the wrong Program Files directory." }
    }
    $command = '"' + $target + '" "%1"'
    $progId = Find-Association $root $classes $extension $command
    if ((Open-Command $root $protocol) -ne $command -or !$progId) {
        throw "$($Case.format) did not register quoted deep link and file handlers."
    }
    if (!(Test-Path -LiteralPath "$appDirectory/only-first-version.txt")) {
        throw "$($Case.format) did not install the first package payload."
    }

    $keep = Join-Path $appDirectory 'app-owned-data.txt'
    Set-Content -LiteralPath $keep -Value 'preserve across upgrade and uninstall'
    Write-Phase "Starting $($Case.format) upgrade."
    Install-Package $Case 'second'
    Write-Phase "Finished $($Case.format) upgrade; checking payload."
    Assert-HookMarkers $hookMarker $upgradeHooks 'upgrade'
    $entry = Find-UninstallEntry $root $uninstall $Case
    if ($entry.DisplayVersion -ne '1.1.0' -or !(Test-Path -LiteralPath "$appDirectory/only-second-version.txt") -or
        (Test-Path -LiteralPath "$appDirectory/only-first-version.txt") -or !(Test-Path -LiteralPath $keep) -or
        !(Test-Path -LiteralPath $link.FullName)) {
        throw "$($Case.format) did not replace obsolete files and preserve app data at the installed location."
    }
    $launchFailure = $null
    try {
        Write-Phase "Starting $($Case.format) WebView smoke."
        $smoke = Invoke-InstallerProcess $target '--smoke --no-tray' "$($Case.format) installed Sharpite app"
        if ($smoke -notmatch '(?m)^PASS: native webview, generated C# call, broadcast and typed frontend request\r?$') {
            throw "$($Case.format) installed app did not finish its WebView2 smoke."
        }
        Write-Phase "Starting $($Case.format) shell activation."
        Test-ShellActivation $Case $appDirectory $progId
    } catch { $launchFailure = $_ }

    Write-Phase "Starting $($Case.format) uninstall."
    if ($Case.format -eq 'msi') {
        Invoke-MsiPackage (Join-Path $packageDirectory $Case.second) '/x' 'uninstall'
    } else {
        $uninstaller = Join-Path $appDirectory 'uninstall.exe'
        if (!(Test-Path -LiteralPath $uninstaller -PathType Leaf)) { throw 'NSIS did not install its uninstaller.' }
        $null = Invoke-InstallerProcess $uninstaller '/S' "$($Case.format) uninstall"
    }
    Write-Phase "Finished $($Case.format) uninstall; checking removal."
    $limit = [DateTime]::UtcNow.AddSeconds(20)
    # NSIS can return from its launcher while the temporary uninstaller is
    # still removing shortcuts and registrations after deleting the payload.
    do {
        $remaining = @(
            if (Test-Path -LiteralPath $target) { 'app executable' }
            if (Test-Path -LiteralPath "$appDirectory/only-second-version.txt") { 'upgrade payload' }
            if (Test-Path -LiteralPath $link.FullName) { 'Start menu shortcut' }
            if (Find-UninstallEntry $root $uninstall $Case) { 'uninstall registration' }
            if (Open-Command $root $protocol) { 'protocol handler' }
            if (Find-Association $root $classes $extension $command) { 'file association' }
            if ($Case.format -eq 'nsis' -and (Test-Path -LiteralPath $uninstaller)) { 'uninstaller' }
            if ($hookMarker -and @(Get-Content -LiteralPath $hookMarker -ErrorAction SilentlyContinue).Count -lt $finalHooks.Count) {
                'hook completion'
            }
        )
        if (!$remaining.Count) { break }
        Start-Sleep -Milliseconds 250
    } while ([DateTime]::UtcNow -lt $limit)
    if ($hookMarker) {
        Assert-HookMarkers $hookMarker $finalHooks 'ordinary uninstall'
        Copy-Item -LiteralPath $hookMarker -Destination (Join-Path $resultDirectory 'nsis-hooks.txt')
        Write-Phase 'PASS: NSIS hook order at install, upgrade pruning and uninstall.'
    }
    if ($remaining.Count) {
        throw "$($Case.format) left installed components behind: $($remaining -join ', ')."
    }
    if (!(Test-Path -LiteralPath $keep) -or (Get-Content -LiteralPath $keep -Raw).TrimEnd() -cne 'preserve across upgrade and uninstall') {
        throw "$($Case.format) removed or changed app data on uninstall."
    }
    Add-Content -LiteralPath "$resultDirectory/probe.log" -Value "PASS: $($Case.format) install, registration, upgrade and removal."
    if ($launchFailure) { throw $launchFailure }
    Add-Content -LiteralPath "$resultDirectory/probe.log" -Value "PASS: $($Case.format) installed WebView2 first run."
    } finally { $root.Dispose() }
}

try {
    Initialize-ShellProbe
    # Windows PowerShell emits the entire JSON array as one pipeline item.
    $cases = Get-Content -LiteralPath "$inputDirectory/cases.json" -Raw | ConvertFrom-Json
    if (!$cases -or $cases.Count -gt 2 -or @($cases.format | Sort-Object -Unique).Count -ne $cases.Count) {
        throw 'Expected one or two distinct installer cases.'
    }
    if ($CiInputDirectory) {
        if ($cases.Count -ne 2 -or @($cases.format | Sort-Object -Unique).Count -ne 2) { throw 'Expected the two generated installer cases.' }
        foreach ($case in $cases) {
            if ($case.format -cnotin 'msi', 'nsis' -or $case.scope -cne $fixtureScope -or
                $case.architecture -cnotin 'x86', 'x64', 'arm64' -or
                $case.id -cne "org.sharpite.installer.$($case.format).$fixtureNonce" -or
                $case.name -cne "Sharpite $($case.format) installer $fixtureNonce" -or
                $case.publisher -cne 'Sharpite Test Publisher' -or $case.executable -cne 'Sharpite.Demo.exe' -or
                ($case.format -eq 'nsis' -and $case.startMenuFolder -cne ('Sharpite$Installer-' + $fixtureNonce)) -or
                ($case.format -eq 'msi' -and $null -ne $case.startMenuFolder) -or
                ($case.format -eq 'nsis' -and $case.hookMarkerFile -cne ('SharpiteInstallerHooks-' + $fixtureNonce + '.log')) -or
                ($case.format -eq 'msi' -and $null -ne $case.hookMarkerFile) -or
                @($case.schemes).Count -ne 1 -or $case.schemes[0] -cne "sharpite-$($case.format)-$fixtureNonce" -or
                @($case.fileAssociations).Count -ne 1 -or @($case.fileAssociations[0].extensions).Count -ne 1 -or
                $case.fileAssociations[0].extensions[0] -cne "sp$($case.format[0])$fixtureNonce") {
                throw 'Unexpected installer case in disposable CI fixture.'
            }
            $extension = if ($case.format -eq 'msi') { 'msi' } else { 'exe' }
            if ($case.first -cne "$($case.format)-first.$extension" -or $case.second -cne "$($case.format)-second.$extension") {
                throw 'Unexpected installer filenames in disposable CI fixture.'
            }
            foreach ($name in $case.first, $case.second) {
                $file = Get-Item -LiteralPath (Join-Path $inputDirectory $name) -Force
                if ($file.PSIsContainer -or ($file.Attributes -band [IO.FileAttributes]::ReparsePoint)) {
                    throw 'Installer files must be ordinary files within the generated fixture.'
                }
            }
        }
    }
    if ($ShellHelper) {
        $valid = $false
        foreach ($case in $cases) {
            $uri = "$($case.schemes[0])://open/verify?message=hello%20world"
            $document = Join-Path $resultDirectory "document with spaces.$($case.fileAssociations[0].extensions[0])"
            if ($ShellTarget -ceq $uri -and !$ShellProgId) { $valid = $true }
            if ([string]::Equals($ShellTarget, $document, [StringComparison]::OrdinalIgnoreCase) -and
                $ShellProgId -cmatch '^Sharpite\.(NSIS|File)\.[0-9A-Fa-f]+$') { $valid = $true }
        }
        if (!$valid) { throw 'Invalid installer shell activation target.' }
        [SharpiteInstallerShellProbe]::Open($ShellTarget, $ShellProgId)
        exit 0
    }
    $packageDirectory = $inputDirectory
    $msiLogDirectory = $resultDirectory
    if (!$CiInputDirectory) {
        $packageDirectory = Join-Path ([IO.Path]::GetTempPath()) "sharpite-installers-$([Guid]::NewGuid().ToString('N'))"
        $msiLogDirectory = $packageDirectory
        New-Item -ItemType Directory -Path $packageDirectory | Out-Null
        foreach ($case in $cases) {
            foreach ($name in $case.first, $case.second) {
                if ($name -cnotmatch '^(nsis-(first|second)\.exe|msi-(first|second)\.msi)$') {
                    throw 'Unexpected installer filename in the Sandbox fixture.'
                }
                Copy-Item -LiteralPath (Join-Path $inputDirectory $name) -Destination $packageDirectory
            }
        }
        if (Test-Path -LiteralPath (Join-Path $inputDirectory 'webview2/msedgewebview2.exe') -PathType Leaf) {
            Write-Phase 'Staging the Fixed Version WebView2 Runtime in Windows Sandbox.'
            . (Join-Path $inputDirectory 'windows-sandbox-webview2.ps1')
            Install-SandboxWebView2 $inputDirectory $packageDirectory
            Write-Phase 'Finished staging the Fixed Version WebView2 Runtime.'
        }
    }
    $failures = foreach ($case in $cases) {
        try { Test-Installer $case }
        catch {
            $_ | Out-String | Add-Content -LiteralPath "$resultDirectory/probe.log"
            Write-Warning "$($case.format) verification failed: $($_.Exception.Message)"
            "$($case.format): $_"
        }
    }
    $formats = ($cases | ForEach-Object { $_.format.ToUpperInvariant() }) -join ' and '
    $message = if ($failures) { 'FAIL: ' + ($failures -join ' | ') }
        else { "PASS: $formats install, Start menu, shell protocol and document delivery, upgrade, WebView2 startup, and uninstall in $environmentLabel." }
} catch {
    if ($ShellHelper) { throw }
    $message = "FAIL: $_"
    $_ | Out-String | Add-Content -LiteralPath "$resultDirectory/probe.log"
}
Set-Content -LiteralPath "$resultDirectory/result.tmp" -Value $message -Encoding UTF8
Move-Item -LiteralPath "$resultDirectory/result.tmp" -Destination "$resultDirectory/result.txt"
