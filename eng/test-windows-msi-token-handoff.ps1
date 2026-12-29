#Requires -Version 7.3
[CmdletBinding()]
param(
    [switch] $BuildOnly,
    [switch] $WithCiGuest,
    [ValidateSet('x86','x64')] [string] $Architecture = 'x64',
    [ValidateSet('wix7')] [string] $AcceptWixEula
)

$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
if (!$IsWindows -or [Runtime.InteropServices.RuntimeInformation]::ProcessArchitecture -ne 'X64') {
    throw 'Run this MSI qualification in x64 Windows PowerShell.'
}
if ($BuildOnly.IsPresent -eq $WithCiGuest.IsPresent) { throw 'Choose exactly one of -BuildOnly or -WithCiGuest.' }
if ($WithCiGuest) {
    if ($env:GITHUB_ACTIONS -cne 'true' -or $env:SHARPITE_CI_RUNNER -cne 'github-hosted' -or
        $env:RUNNER_ENVIRONMENT -cne 'github-hosted' -or $env:RUNNER_OS -cne 'Windows' -or
        $env:GITHUB_REPOSITORY -cne 'ShadowNineX/Sharpite' -or $env:GITHUB_EVENT_NAME -cnotin 'push', 'workflow_dispatch' -or
        !$env:RUNNER_TEMP -or ![IO.Path]::IsPathFullyQualified($env:RUNNER_TEMP)) {
        throw 'Executing the inert MSIs requires a disposable GitHub-hosted Windows runner.'
    }
    $runnerIdentity = [Security.Principal.WindowsIdentity]::GetCurrent()
    if ($runnerIdentity.IsSystem -or ![Security.Principal.WindowsPrincipal]::new($runnerIdentity).IsInRole(
        [Security.Principal.WindowsBuiltInRole]::Administrator)) {
        throw 'Use an elevated hosted runner account with an unelevated interactive linked token.'
    }
}

$wix = (Get-Command wix -CommandType Application).Source
$version = (& $wix --version | Select-Object -First 1)
$wixOptions = @(if ($version -match '^7\.' -and $AcceptWixEula) { '-acceptEula'; $AcceptWixEula })
$root = (Resolve-Path "$PSScriptRoot/..").Path
$scratch = if ($WithCiGuest) { (Resolve-Path -LiteralPath $env:RUNNER_TEMP).Path }
    elseif ($env:CODEX_BUILD_OUT) { $env:CODEX_BUILD_OUT }
    else { Join-Path $root 'artifacts' }
$nonce = [Guid]::NewGuid().ToString('N')
$fixture = Join-Path $scratch "sharpite-msi-token-$nonce"
if ($fixture -match '["\[\]\x00-\x1f]') { throw 'The fixture path cannot contain MSI formatting characters.' }
New-Item -ItemType Directory -Path $fixture | Out-Null
$recorder = Join-Path $fixture 'TokenProbe.exe'
$source = Join-Path $fixture 'TokenProbe.cs'
$csc = Join-Path $env:SystemRoot 'Microsoft.NET/Framework64/v4.0.30319/csc.exe'
Set-Content -LiteralPath $source -Encoding utf8 -Value @'
using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Principal;

internal static class TokenProbe
{
    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool GetTokenInformation(IntPtr token, int informationClass, out int value, int size, out int written);

    public static int Main(string[] args)
    {
        if (args.Length != 2 || (args[0] != "user" && args[0] != "machine") ||
            !Path.IsPathRooted(args[1]) || Path.GetFileName(args[1]) != args[0] + ".token.txt") return 2;
        using (var identity = WindowsIdentity.GetCurrent())
        {
            int elevation, written;
            if (!GetTokenInformation(identity.Token, 20, out elevation, sizeof(int), out written) ||
                written != sizeof(int) || identity.User == null) return 3;
            var principal = new WindowsPrincipal(identity);
            bool interactive = principal.IsInRole(new SecurityIdentifier("S-1-5-4")) ||
                principal.IsInRole(new SecurityIdentifier("S-1-5-14"));
            using (var stream = new FileStream(args[1], FileMode.CreateNew, FileAccess.Write, FileShare.None))
            using (var report = new StreamWriter(stream))
            {
                report.WriteLine(identity.User.Value);
                report.WriteLine(elevation == 0 ? "unelevated" : "elevated");
                report.WriteLine(interactive ? "interactive" : "non-interactive");
                report.WriteLine(IntPtr.Size == 4 ? "x86" : "x64");
            }
        }
        return 17; // Checked Type 2 failure forces rollback before InstallFiles.
    }
}
'@
& $csc /nologo /target:winexe "/platform:$Architecture" "/out:$recorder" $source

function Escape-Xml([string] $Value) { [Security.SecurityElement]::Escape($Value) }

$payload = Join-Path $fixture 'inert.txt'
Set-Content -LiteralPath $payload 'This inert fixture must never reach InstallFiles.'
$packages = @{}
$installer = New-Object -ComObject WindowsInstaller.Installer
try {
    foreach ($scope in 'user', 'machine') {
        $perUser = $scope -eq 'user'
        $impersonate = if ($perUser) { 'yes' } else { 'no' }
        $packageScope = if ($perUser) { 'perUser' } else { 'perMachine' }
        $folder = if ($perUser) { 'LocalAppDataFolder' } elseif ($Architecture -eq 'x86') { 'ProgramFilesFolder' } else { 'ProgramFiles64Folder' }
        $registryRoot = if ($perUser) { 'HKCU' } else { 'HKLM' }
        $product = [Guid]::NewGuid().ToString('B')
        $upgrade = [Guid]::NewGuid().ToString('B')
        $component = [Guid]::NewGuid().ToString('B')
        $report = Join-Path $fixture "$scope.token.txt"
        $command = Escape-Xml "$scope `"$report`""
        $authoring = Join-Path $fixture "$scope.wxs"
        $package = Join-Path $fixture "$scope.msi"
        Set-Content -LiteralPath $authoring -Encoding utf8 -Value @"
<Wix xmlns="http://wixtoolset.org/schemas/v4/wxs">
  <Package Name="Sharpite inert MSI token $nonce" Manufacturer="Sharpite test" Version="1.0.0" ProductCode="$product" UpgradeCode="$upgrade" Scope="$packageScope">
    <MediaTemplate EmbedCab="yes" />
    <MajorUpgrade Schedule="afterInstallInitialize" DowngradeErrorMessage="A newer fixture is present." />
    <StandardDirectory Id="$folder">
      <Directory Id="INSTALLFOLDER" Name="SharpiteMsiToken-$nonce">
        <Component Id="Inert" Guid="$component">
          <RegistryValue Root="$registryRoot" Key="Software\SharpiteMsiToken\$nonce" Name="Inert" Value="1" Type="integer" KeyPath="yes" />
          <File Source="$(Escape-Xml $payload)" />
        </Component>
      </Directory>
    </StandardDirectory>
    <Feature Id="Probe"><ComponentRef Id="Inert" /></Feature>
    <Binary Id="TokenRecorder" SourceFile="$(Escape-Xml $recorder)" />
    <CustomAction Id="RecordProcessToken" BinaryRef="TokenRecorder" ExeCommand="$command" Execute="deferred" Impersonate="$impersonate" Return="check" />
    <InstallExecuteSequence>
      <Custom Action="RecordProcessToken" After="RemoveExistingProducts" Condition='NOT Installed AND NOT (REMOVE~="ALL")' />
    </InstallExecuteSequence>
  </Package>
</Wix>
"@
        & $wix build $authoring -arch $Architecture -intermediatefolder $fixture -pdbtype none -o $package @wixOptions
        $database = $installer.OpenDatabase($package, 0)
        try {
            $view = $database.OpenView('SELECT `Type`, `Source`, `Target` FROM `CustomAction` WHERE `Action` = ''RecordProcessToken''')
            try {
                [void]$view.Execute()
                $row = $view.Fetch()
                $type = if ($perUser) { 0x402 } else { 0xC02 }
                if (!$row -or $row.IntegerData(1) -ne $type -or $row.StringData(2) -cne 'TokenRecorder' -or
                    $row.StringData(3) -cne "$scope `"$report`"") { throw "Incorrect Type 2 authoring for $scope." }
            } finally {
                if ($row) { [void][Runtime.InteropServices.Marshal]::ReleaseComObject($row); $row = $null }
                [void]$view.Close()
                [void][Runtime.InteropServices.Marshal]::ReleaseComObject($view)
            }
            $view = $database.OpenView('SELECT `Action`, `Condition`, `Sequence` FROM `InstallExecuteSequence`')
            try {
                [void]$view.Execute()
                $sequence = @{}
                while ($row = $view.Fetch()) {
                    try { $sequence[$row.StringData(1)] = @{ Condition = $row.StringData(2); Sequence = $row.IntegerData(3) } }
                    finally { [void][Runtime.InteropServices.Marshal]::ReleaseComObject($row) }
                }
                $action = $sequence['RecordProcessToken']
                if (!$action -or $action.Condition -cne 'NOT Installed AND NOT (REMOVE~="ALL")' -or
                    !$sequence['RemoveExistingProducts'] -or !$sequence['InstallFiles'] -or
                    $action.Sequence -le $sequence['RemoveExistingProducts'].Sequence -or
                    $action.Sequence -ge $sequence['InstallFiles'].Sequence) { throw "Incorrect Type 2 schedule for $scope." }
            } finally {
                [void]$view.Close()
                [void][Runtime.InteropServices.Marshal]::ReleaseComObject($view)
            }
        } finally { [void][Runtime.InteropServices.Marshal]::ReleaseComObject($database) }
        $packages[$scope] = @{ Package = $package; Product = $product; Report = $report }
        Write-Output "PASS: $Architecture $scope inert MSI checked deferred Type 2 table"
    }
} finally { [void][Runtime.InteropServices.Marshal]::ReleaseComObject($installer) }

Add-Type -TypeDefinition @'
using System;
using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;
using Microsoft.Win32.SafeHandles;

public static class SharpiteMsiTokenClient
{
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct StartupInfo
    {
        internal int Size;
        internal string Reserved, Desktop, Title;
        internal int X, Y, XSize, YSize, XCount, YCount, Fill, Flags;
        internal short ShowWindow, ReservedSize;
        internal IntPtr Reserved2, Input, Output, Error;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ProcessInfo
    {
        internal IntPtr Process, Thread;
        internal int ProcessId, ThreadId;
    }

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool GetTokenInformation(SafeAccessTokenHandle token, int informationClass, out IntPtr value, int size, out int returned);
    [DllImport("advapi32.dll", EntryPoint = "GetTokenInformation", SetLastError = true)]
    private static extern bool ReadTokenElevation(SafeAccessTokenHandle token, int informationClass, out int value, int size, out int returned);
    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool DuplicateTokenEx(SafeAccessTokenHandle token, int access, IntPtr attributes, int level, int type, out SafeAccessTokenHandle duplicate);
    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CreateProcessWithTokenW(SafeAccessTokenHandle token, int logonFlags, string application,
        StringBuilder command, int creationFlags, IntPtr environment, string directory, ref StartupInfo startup, out ProcessInfo process);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint WaitForSingleObject(SafeProcessHandle handle, uint timeout);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetExitCodeProcess(SafeProcessHandle process, out int exitCode);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr handle);

    public static bool HasSplitToken()
    {
        using var runner = WindowsIdentity.GetCurrent();
        const int elevationType = 18;
        if (!ReadTokenElevation(runner.AccessToken, elevationType, out var type, sizeof(int), out var size) ||
            size != sizeof(int))
            throw new Win32Exception(Marshal.GetLastWin32Error(), "Cannot read the hosted runner's token elevation type.");
        switch (type)
        {
            case 1: return false; // TokenElevationTypeDefault: no linked token exists.
            case 2: return true;  // TokenElevationTypeFull: RunFiltered validates the linked token.
            default: throw new InvalidOperationException("The MSI token fixture requires an elevated runner.");
        }
    }

    public static int RunFiltered(string installer, string package, string log, string directory)
    {
        using var runner = WindowsIdentity.GetCurrent();
        if (!GetTokenInformation(runner.AccessToken, 19, out var raw, IntPtr.Size, out var size) ||
            raw == IntPtr.Zero || size != IntPtr.Size)
            throw new Win32Exception(Marshal.GetLastWin32Error(), "The hosted runner has no linked token for the per-user MSI client.");
        using var linked = new SafeAccessTokenHandle(raw);
        const int assignPrimaryDuplicateQuery = 0x000B;
        if (!DuplicateTokenEx(linked, assignPrimaryDuplicateQuery, IntPtr.Zero, 2, 1, out var primary))
            throw new Win32Exception(Marshal.GetLastWin32Error(), "Cannot duplicate the hosted runner's linked primary token.");
        using (primary)
        {
            using var filtered = new WindowsIdentity(primary.DangerousGetHandle());
            var principal = new WindowsPrincipal(filtered);
            if (filtered.User == null || !filtered.User.Equals(runner.User) || filtered.IsSystem ||
                !ReadTokenElevation(primary, 20, out var elevated, sizeof(int), out var elevationSize) ||
                elevationSize != sizeof(int) || elevated != 0 ||
                !(principal.IsInRole(new SecurityIdentifier("S-1-5-4")) || principal.IsInRole(new SecurityIdentifier("S-1-5-14"))))
                throw new InvalidOperationException("The linked token is not the hosted runner's unelevated interactive identity.");

            var startup = new StartupInfo { Size = Marshal.SizeOf<StartupInfo>() };
            var command = new StringBuilder($"\"{installer}\" /i \"{package}\" /qn /norestart /l*v \"{log}\"");
            if (!CreateProcessWithTokenW(primary, 0, installer, command, 0x08000000, IntPtr.Zero, directory, ref startup, out var child))
                throw new Win32Exception(Marshal.GetLastWin32Error(), "Could not start the filtered per-user MSI client.");
            using var process = new SafeProcessHandle(child.Process, true);
            CloseHandle(child.Thread);
            if (WaitForSingleObject(process, 90000) != 0)
                throw new TimeoutException("Per-user MSI client did not exit. The disposable runner must be torn down.");
            if (!GetExitCodeProcess(process, out var exitCode)) throw new Win32Exception(Marshal.GetLastWin32Error());
            return exitCode;
        }
    }
}
'@
if ($BuildOnly) { return }

$msiexec = Join-Path $env:SystemRoot 'System32/msiexec.exe'
$hasSplitToken = [SharpiteMsiTokenClient]::HasSplitToken()
if (!$hasSplitToken) {
    $availability = 'UNAVAILABLE: the hosted runner has no linked unelevated token for the per-user MSI prerequisite check.'
    Write-Output $availability
    if ($env:GITHUB_STEP_SUMMARY) { Add-Content -LiteralPath $env:GITHUB_STEP_SUMMARY -Value $availability }
}
$installer = New-Object -ComObject WindowsInstaller.Installer
try {
    foreach ($scope in 'user', 'machine') {
        if ($scope -eq 'user' -and !$hasSplitToken) { continue }
        $case = $packages[$scope]
        $log = Join-Path $fixture "$scope.log"
        $exitCode = if ($scope -eq 'user') {
            [SharpiteMsiTokenClient]::RunFiltered($msiexec, $case.Package, $log, $fixture)
        } else {
            $start = [Diagnostics.ProcessStartInfo]::new($msiexec)
            $start.WorkingDirectory = $fixture
            $start.UseShellExecute = $false
            foreach ($argument in '/i', $case.Package, '/qn', '/norestart', '/l*v', $log) {
                $start.ArgumentList.Add($argument)
            }
            $process = [Diagnostics.Process]::Start($start)
            try {
                if (!$process.WaitForExit(90000)) { throw "Machine MSI client timed out. See $log." }
                $process.ExitCode
            } finally { $process.Dispose() }
        }
        if ($exitCode -ne 1603 -or !(Test-Path -LiteralPath $case.Report -PathType Leaf)) {
            throw "Inert $scope MSI did not report its token and roll back. Exit $exitCode. See $log."
        }
        $report = @(Get-Content -LiteralPath $case.Report)
        $sid = if ($scope -eq 'user') { $runnerIdentity.User.Value } else { 'S-1-5-18' }
        $elevation = if ($scope -eq 'user') { 'unelevated' } else { 'elevated' }
        if ($report.Count -ne 4 -or $report[0] -cne $sid -or $report[1] -cne $elevation -or
            ($scope -eq 'user' -and $report[2] -cne 'interactive') -or $report[3] -cne $Architecture) {
            throw "Unexpected identity, elevation, interactive group or architecture for the $scope MSI Type 2 process. See $log."
        }
        if ($installer.ProductState($case.Product) -ne -1) { throw "The $scope inert MSI left a registered product." }
        if ($scope -eq 'user') {
            Write-Output "PASS: $Architecture deferred per-user Type 2 ran as the unelevated interactive runner identity and rolled back"
        } else {
            Write-Output "PASS: $Architecture deferred per-machine Type 2 ran as elevated LocalSystem and rolled back"
        }
    }
} finally {
    [void][Runtime.InteropServices.Marshal]::ReleaseComObject($installer)
    $runnerIdentity.Dispose()
}
