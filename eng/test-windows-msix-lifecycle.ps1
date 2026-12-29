#Requires -Version 7.3
[CmdletBinding(DefaultParameterSetName = 'Build')]
param(
    [Parameter(Mandatory, ParameterSetName = 'Build')] [switch] $BuildOnly,
    [Parameter(Mandatory, ParameterSetName = 'Hosted')] [switch] $WithCiGuest,
    [Parameter(Mandatory)] [ValidateSet('win-x64', 'win-x86', 'win-arm64')] [string] $RuntimeIdentifier,
    [Parameter(ParameterSetName = 'Build')] [Parameter(ParameterSetName = 'Hosted')] [string] $CliDll,
    [Parameter(Mandatory, ParameterSetName = 'Activation')] [ValidateSet('launch', 'protocol', 'file')] [string] $Activation,
    [Parameter(Mandatory, ParameterSetName = 'Activation')] [ValidatePattern('^[0-9a-f]{32}$')] [string] $Nonce,
    [Parameter(Mandatory, ParameterSetName = 'Activation')] [ValidatePattern('^[a-z0-9]{13}$')] [string] $PublisherId
)

$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
if (!$IsWindows) { throw 'MSIX verification requires Windows.' }
if (!$BuildOnly -and !$WithCiGuest -and !$Activation) { throw 'Select build-only or hosted verification explicitly.' }
if (!$BuildOnly -and ($env:GITHUB_ACTIONS -cne 'true' -or
    $env:RUNNER_ENVIRONMENT -cne 'github-hosted' -or $env:SHARPITE_CI_RUNNER -cne 'github-hosted' -or
    $env:RUNNER_OS -cne 'Windows' -or $env:GITHUB_REPOSITORY -cne 'ShadowNineX/Sharpite' -or
    $env:GITHUB_EVENT_NAME -cnotin 'push', 'workflow_dispatch')) {
    throw 'Signing trust, deployment and Shell activation require a disposable owning GitHub-hosted Windows runner.'
}
$hostArchitecture = [Runtime.InteropServices.RuntimeInformation]::OSArchitecture.ToString().ToLowerInvariant()
$architecture = $RuntimeIdentifier.Substring(4)
if (!$BuildOnly -and ([Runtime.InteropServices.RuntimeInformation]::ProcessArchitecture.ToString() -ine $hostArchitecture -or
    (($architecture -eq 'x86' -and $hostArchitecture -ne 'x64') -or
     ($architecture -ne 'x86' -and $architecture -ne $hostArchitecture)))) {
    throw "Run $RuntimeIdentifier MSIX qualification with native PowerShell for its hosted desktop."
}

$repo = (Resolve-Path -LiteralPath "$PSScriptRoot/..").ProviderPath
$artifacts = Join-Path $repo 'artifacts'
if (!$Nonce) { $Nonce = [Guid]::NewGuid().ToString('N') }
$name = "Sharpite.Msix.$Nonce"
$publisher = "CN=Sharpite Test $Nonce"
$scheme = "spmsix-$Nonce"
$extension = ".spx$($Nonce.Substring(0, 12))"
$uri = "$($scheme)://open/report%20one?tag=a%2Bb%25&order=two#section"
$fixture = Join-Path $artifacts "msix-lifecycle-$Nonce"
$document = Join-Path $fixture "Report #100% sample$extension"

if ($Activation) {
    $item = Get-Item -LiteralPath $fixture
    if (!$item.PSIsContainer -or $item.Attributes.HasFlag([IO.FileAttributes]::ReparsePoint)) {
        throw 'Shell activation requires the exact disposable MSIX fixture directory.'
    }
    Add-Type -TypeDefinition @'
using System;
using System.Runtime.InteropServices;

public static class SharpiteMsixActivation
{
    [ComImport, Guid("2E941141-7F97-4756-BA1D-9DECDE894A3D"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface ActivationManager
    {
        [PreserveSig] int ActivateApplication([MarshalAs(UnmanagedType.LPWStr)] string name,
            [MarshalAs(UnmanagedType.LPWStr)] string arguments, uint options, out uint pid);
        [PreserveSig] int ActivateForFile([MarshalAs(UnmanagedType.LPWStr)] string name, IntPtr files,
            [MarshalAs(UnmanagedType.LPWStr)] string verb, out uint pid);
        [PreserveSig] int ActivateForProtocol([MarshalAs(UnmanagedType.LPWStr)] string name, IntPtr items, out uint pid);
    }

    [DllImport("ole32.dll", ExactSpelling = true)]
    private static extern int CoCreateInstance(ref Guid clsid, IntPtr outer, uint context, ref Guid iid, out IntPtr result);
    [DllImport("ole32.dll", ExactSpelling = true)]
    private static extern int CoInitializeEx(IntPtr reserved, uint flags);
    [DllImport("ole32.dll", ExactSpelling = true)]
    private static extern void CoUninitialize();
    [DllImport("shell32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int SHCreateItemFromParsingName(string path, IntPtr context, ref Guid iid, out IntPtr item);
    [DllImport("shell32.dll", ExactSpelling = true)]
    private static extern int SHCreateShellItemArrayFromShellItem(IntPtr item, ref Guid iid, out IntPtr array);

    public static uint Activate(string name, string kind, string target)
    {
        Marshal.ThrowExceptionForHR(CoInitializeEx(IntPtr.Zero, 2));
        try { return ActivateInApartment(name, kind, target); }
        finally { CoUninitialize(); }
    }

    private static uint ActivateInApartment(string name, string kind, string target)
    {
        var clsid = new Guid("45BA127D-10A8-46EA-8AB7-56EA9078943C");
        var iid = typeof(ActivationManager).GUID;
        Marshal.ThrowExceptionForHR(CoCreateInstance(ref clsid, IntPtr.Zero, 4, ref iid, out IntPtr raw));
        try
        {
            var manager = (ActivationManager)Marshal.GetObjectForIUnknown(raw);
            try
            {
                uint pid;
                if (kind == "launch")
                {
                    Marshal.ThrowExceptionForHR(manager.ActivateApplication(name, "", 2, out pid));
                    return pid;
                }

                var itemIid = new Guid("43826D1E-E718-42EE-BC55-A1E261C37BFE");
                var arrayIid = new Guid("B63EA76D-1F85-456F-A19C-48159EFA858B");
                IntPtr item = IntPtr.Zero, array = IntPtr.Zero;
                try
                {
                    Marshal.ThrowExceptionForHR(SHCreateItemFromParsingName(target, IntPtr.Zero, ref itemIid, out item));
                    Marshal.ThrowExceptionForHR(SHCreateShellItemArrayFromShellItem(item, ref arrayIid, out array));
                    int result = kind == "file"
                        ? manager.ActivateForFile(name, array, "open", out pid)
                        : manager.ActivateForProtocol(name, array, out pid);
                    Marshal.ThrowExceptionForHR(result);
                    return pid;
                }
                finally
                {
                    if (array != IntPtr.Zero) Marshal.Release(array);
                    if (item != IntPtr.Zero) Marshal.Release(item);
                }
            }
            finally { Marshal.ReleaseComObject(manager); }
        }
        finally { Marshal.Release(raw); }
    }
}
'@
    $target = switch ($Activation) {
        protocol { $uri }
        file {
            $item = Get-Item -LiteralPath $document
            if ($item.PSIsContainer -or $item.Attributes.HasFlag([IO.FileAttributes]::ReparsePoint)) {
                throw 'Expected an ordinary fixture document.'
            }
            $item.FullName
        }
        launch { '' }
    }
    $processId = [SharpiteMsixActivation]::Activate("$($name)_$PublisherId!App", $Activation, $target)
    if (!$processId) { throw 'The packaged activation returned no process.' }
    [IO.File]::WriteAllText((Join-Path $fixture "$Activation.pid"), $processId.ToString())
    return
}

$versions = @('1.0.0.0', '1.0.1.0')
$expectedMachine = @{ x64 = 'Amd64'; x86 = 'I386'; arm64 = 'Arm64' }[$architecture]
$sdkRoot = Join-Path ([Environment]::GetEnvironmentVariable('ProgramFiles(x86)')) 'Windows Kits/10/bin'
$sdk = Get-ChildItem -LiteralPath $sdkRoot -Directory | Where-Object {
    $_.Name -match '^10\.\d+\.\d+\.\d+$' -and
    (Test-Path -LiteralPath (Join-Path $_.FullName "$hostArchitecture/makeappx.exe") -PathType Leaf) -and
    ($BuildOnly -or (Test-Path -LiteralPath (Join-Path $_.FullName "$hostArchitecture/signtool.exe") -PathType Leaf))
} | Sort-Object { [Version]$_.Name } -Descending | Select-Object -First 1
if (!$sdk) { throw "The $hostArchitecture Windows SDK must provide MakeAppx and, for hosted verification, SignTool." }
$makeAppx = Join-Path $sdk.FullName "$hostArchitecture/makeappx.exe"
$signTool = Join-Path $sdk.FullName "$hostArchitecture/signtool.exe"
if ($CliDll) {
    $item = Get-Item -LiteralPath $CliDll
    if ($item.PSIsContainer -or $item.Extension -ine '.dll') { throw 'Pass the published Sharpite CLI DLL.' }
    $CliDll = $item.FullName
}

if (!$BuildOnly) {
    $user = [Security.Principal.WindowsIdentity]::GetCurrent()
    try {
        $role = [Security.Principal.WindowsPrincipal]::new($user)
        $session = (Get-Process -Id $PID).SessionId
        if ($user.IsSystem -or !$role.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator) -or $session -eq 0) {
            throw 'The disposable guest requires an elevated desktop user in an interactive session.'
        }
    } finally { $user.Dispose() }
    Import-Module Appx -UseWindowsPowerShell -WarningAction SilentlyContinue
    Get-Command Add-AppxPackage, Get-AppxPackage, Remove-AppxPackage, New-SelfSignedCertificate | Out-Null
    if (Get-AppxPackage -Name $name) { throw 'The generated package identity is already installed.' }
}

if ($BuildOnly -and $env:CODEX_BUILD_OUT) {
    $disposable = (Resolve-Path -LiteralPath $env:CODEX_BUILD_OUT).ProviderPath
    if (!$disposable.StartsWith($artifacts + [IO.Path]::DirectorySeparatorChar, [StringComparison]::OrdinalIgnoreCase)) {
        throw 'The disposable build location must be inside this workspace artifacts directory.'
    }
    $fixture = Join-Path $disposable "msix-lifecycle-$Nonce"
}
New-Item -ItemType Directory -Path "$fixture/frontend" | Out-Null
if (!$BuildOnly) {
    $buildTemp = (New-Item -ItemType Directory -Path "$fixture/build-temp").FullName
    $env:TEMP = $buildTemp
    $env:TMP = $buildTemp
}
$project = Join-Path $fixture 'MsixLifecycleProbe.csproj'
Set-Content -LiteralPath $project @'
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <OutputType>WinExe</OutputType>
    <TargetFramework>net11.0</TargetFramework>
  </PropertyGroup>
  <ItemGroup>
    <ProjectReference Include="$(MsixFixtureRepo)/src/Sharpite/Sharpite.csproj" />
    <Compile Include="$(MsixFixtureRepo)/samples/SmokeTest.cs" Link="SmokeTest.cs" />
  </ItemGroup>
  <Import Project="$(MsixFixtureRepo)/src/Sharpite.Build/Sharpite.targets" />
</Project>
'@
Set-Content -LiteralPath "$fixture/Program.cs" @'
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using Sharpite;
using Sharpite.Samples;

if (!OperatingSystem.IsWindows()) return 1;
var configuration = File.ReadAllLines(Path.Combine(AppContext.BaseDirectory, "fixture.txt"));
if (configuration.Length != 3 || !Guid.TryParseExact(configuration[0], "N", out var nonce)) return 1;
var name = "Sharpite.Msix." + nonce.ToString("N");
var version = configuration[1];
var architecture = configuration[2];
var family = PackageIdentity.ReadFamily();
var fullName = PackageIdentity.ReadFullName();
var aumid = PackageIdentity.ReadApplicationId();
if (!family.StartsWith(name + "_", StringComparison.Ordinal) ||
    !fullName.StartsWith($"{name}_{version}_{architecture}__", StringComparison.Ordinal) ||
    !fullName.EndsWith(family[name.Length..], StringComparison.Ordinal) ||
    aumid != family + "!App" ||
    RuntimeInformation.RuntimeIdentifier != "win-" + architecture)
    return 1;

var localState = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
    "Packages", family, "LocalState");
Directory.CreateDirectory(localState);
using var app = SharpiteApp.CreateBuilder(args).Identity(name, "Sharpite MSIX lifecycle probe")
    .DeepLink("spmsix-" + nonce.ToString("N"))
    .HandleFileExtension("spx" + nonce.ToString("N")[..12])
    .MainWindow(window => window.AllowDesktop(DesktopAccess.Activation))
    .CaptureFrontendErrors().Build();
Environment.ExitCode = 1;
using var smoke = new SmokeTest(TimeProvider.System, 30, error =>
{
    try
    {
        if (error is not null) throw new InvalidOperationException(error);
        var statePath = Path.Combine(localState, "fixture-state.txt");
        if (version == "1.0.0.0" && !File.Exists(statePath))
            File.WriteAllText(statePath, Guid.NewGuid().ToString("N"));
        var state = File.ReadAllText(statePath);
        if (!Guid.TryParseExact(state, "N", out _)) throw new InvalidDataException("Invalid package LocalState.");
        var result = Path.Combine(localState, $"probe-{Environment.ProcessId}.json");
        File.WriteAllText(result + ".tmp", JsonSerializer.Serialize(new
        {
            Family = family, FullName = fullName, ApplicationId = aumid, Version = version, Architecture = architecture,
            ProcessId = Environment.ProcessId, State = state, Links = Probe.Links, Files = Probe.Files
        }));
        File.Move(result + ".tmp", result);
        Environment.ExitCode = 0;
    }
    catch (Exception failure)
    {
        File.WriteAllText(Path.Combine(localState, $"probe-{Environment.ProcessId}.error"), failure.Message);
    }
    finally { app.Quit(); }
});
Probe.Smoke = smoke;
app.Error += error => smoke.Fail($"{error.Source}: {error.Message}");
smoke.Begin("packaged frontend activation readback");
app.Run();
return Environment.ExitCode;

/// <summary>Records the packaged frontend's activation results.</summary>
public static class Probe
{
    internal static SmokeTest Smoke = null!;
    internal static string[] Links = [], Files = [];
    /// <summary>Completes the probe after the generated frontend bindings receive activation.</summary>
    [JsFunction]
    public static void Complete(string[] links, string[] files)
    {
        Links = links;
        Files = files;
        Smoke.Pass();
    }
}

internal static class PackageIdentity
{
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int GetCurrentPackageFamilyName(ref uint length, StringBuilder? value);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int GetCurrentPackageFullName(ref uint length, StringBuilder? value);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int GetCurrentApplicationUserModelId(ref uint length, StringBuilder? value);

    internal static string ReadFamily() => Read(GetCurrentPackageFamilyName);
    internal static string ReadFullName() => Read(GetCurrentPackageFullName);
    internal static string ReadApplicationId() => Read(GetCurrentApplicationUserModelId);
    private delegate int Query(ref uint length, StringBuilder? value);

    private static string Read(Query function)
    {
        uint length = 0;
        if (function(ref length, null) != 122 || length is 0 or > 1024)
            throw new InvalidOperationException("The process has no expected AppX package identity.");
        var value = new StringBuilder((int)length);
        if (function(ref length, value) != 0) throw new InvalidOperationException("Package identity changed.");
        return value.ToString();
    }
}
'@
Set-Content -LiteralPath "$fixture/frontend/index.html" '<!doctype html><meta charset="utf-8"><title>MSIX lifecycle probe</title><script type="module" src="/check.js"></script>'
Set-Content -LiteralPath "$fixture/frontend/check.js" @'
import { complete, desktop } from '/sharpite/bindings.js';
await complete(await desktop.activation.getInitialDeepLinks(), await desktop.activation.getInitialFiles());
'@

function Read-Machine([string] $File) {
    $image = [Reflection.PortableExecutable.PEReader]::new([IO.File]::OpenRead($File))
    try { return $image.PEHeaders.CoffHeader.Machine.ToString() } finally { $image.Dispose() }
}

$publish = Join-Path $fixture 'publish'
$publishArgs = @('publish', $project, '-c', 'Release', '-r', $RuntimeIdentifier, '--self-contained', 'true',
    '-o', $publish, "-p:MsixFixtureRepo=$repo", '-p:UseSharedCompilation=false', '--disable-build-servers', '-m:1', '-v:q')
if ($BuildOnly -and $env:CODEX_BUILD_OUT) { $publishArgs += @('--artifacts-path', (Join-Path $env:CODEX_BUILD_OUT 'managed')) }
& dotnet @publishArgs
if ((Read-Machine "$publish/MsixLifecycleProbe.exe") -cne $expectedMachine) {
    throw "The fixture apphost is not $expectedMachine."
}
$native = Join-Path $publish 'sharpite_native.dll'
if (Test-Path -LiteralPath $native -PathType Leaf) {
    if ((Read-Machine $native) -cne $expectedMachine) { throw 'The fixture native adapter architecture does not match.' }
} elseif (!$BuildOnly) {
    throw "Build the Sharpite native adapter for $RuntimeIdentifier before running the hosted fixture."
}

Add-Type -AssemblyName System.Drawing.Common
$packages = @{}
$logo = [Drawing.Image]::FromFile("$repo/src/Sharpite.Build/sharpite.png")
try {
    foreach ($version in $versions) {
        $stage = Join-Path $fixture "stage-$version"
        New-Item -ItemType Directory -Path "$stage/Assets" | Out-Null
        Get-ChildItem -LiteralPath $publish | Copy-Item -Destination $stage -Recurse
        Set-Content -LiteralPath "$stage/fixture.txt" -Value @($Nonce, $version, $architecture)
        $manifest = [xml](Get-Content -LiteralPath "$repo/samples/Sharpite.Demo/packaging/windows/AppxManifest.xml" -Raw)
        $identity = $manifest.Package.Identity
        $identity.Name = $name
        $identity.Publisher = $publisher
        $identity.Version = $version
        $identity.ProcessorArchitecture = $architecture
        $manifest.Package.Properties.DisplayName = "Sharpite MSIX fixture $Nonce"
        $application = $manifest.Package.Applications.Application
        $application.Executable = 'MsixLifecycleProbe.exe'
        $protocol = $application.Extensions.Extension | Where-Object Category -eq 'windows.protocol'
        $protocol.Protocol.Name = $scheme
        $association = $application.Extensions.Extension | Where-Object Category -eq 'windows.fileTypeAssociation'
        $association.FileTypeAssociation.Name = "sharpite-msix-document-$Nonce"
        $association.FileTypeAssociation.SupportedFileTypes.FileType = $extension
        $manifestPath = Join-Path $stage 'AppxManifest.xml'
        $manifest.Save($manifestPath)
        foreach ($asset in @(@('StoreLogo', 50), @('Square150x150Logo', 150), @('Square44x44Logo', 44))) {
            $bitmap = [Drawing.Bitmap]::new($logo, $asset[1], $asset[1])
            try { $bitmap.Save("$stage/Assets/$($asset[0]).png", [Drawing.Imaging.ImageFormat]::Png) }
            finally { $bitmap.Dispose() }
        }
        $package = Join-Path $fixture "$version.msix"
        $packLog = Join-Path $fixture "$version.pack.log"
        try {
            if ($CliDll) {
                & dotnet $CliDll bundle msix --input $stage --manifest $manifestPath --output $package > $packLog
            } else {
                & $makeAppx pack /no /d $stage /p $package > $packLog
            }
        } catch {
            Get-Content -LiteralPath $packLog -Tail 24 -ErrorAction SilentlyContinue | Write-Host
            throw
        }
        $archive = [IO.Compression.ZipFile]::OpenRead($package)
        try {
            foreach ($entry in 'AppxManifest.xml', 'AppxBlockMap.xml', 'MsixLifecycleProbe.exe', 'fixture.txt',
                'Assets/StoreLogo.png', 'Assets/Square150x150Logo.png', 'Assets/Square44x44Logo.png') {
                if (!$archive.GetEntry($entry).Length) { throw "MSIX is missing $entry." }
            }
            $reader = [IO.StreamReader]::new($archive.GetEntry('AppxManifest.xml').Open())
            try { $actualManifest = [xml]$reader.ReadToEnd() } finally { $reader.Dispose() }
            $actualApplication = $actualManifest.Package.Applications.Application
            $actualProtocol = $actualApplication.Extensions.Extension | Where-Object Category -eq 'windows.protocol'
            $actualAssociation = $actualApplication.Extensions.Extension | Where-Object Category -eq 'windows.fileTypeAssociation'
            if ($actualManifest.Package.Identity.Name -cne $name -or $actualManifest.Package.Identity.Publisher -cne $publisher -or
                $actualManifest.Package.Identity.ProcessorArchitecture -cne $architecture -or
                $actualManifest.Package.Identity.Version -cne $version -or
                $actualApplication.Id -cne 'App' -or $actualApplication.Executable -cne 'MsixLifecycleProbe.exe' -or
                $actualProtocol.Protocol.Name -cne $scheme -or
                $actualAssociation.FileTypeAssociation.SupportedFileTypes.FileType -cne $extension -or
                $actualAssociation.FileTypeAssociation.Parameters -cne '"%1"') {
                throw 'The packaged manifest does not match the fixture identity and activation contracts.'
            }
        } finally { $archive.Dispose() }
        $packages[$version] = $package
    }
} finally { $logo.Dispose() }

if ($BuildOnly) {
    Write-Output "PASS: $RuntimeIdentifier unsigned MSIX fixture builds for both versions under $fixture"
    return
}

function Confirm-FixtureSignature([string] $Package, [string] $Thumbprint) {
    & $signTool verify /pa /all $Package
    Add-Type -AssemblyName System.Security.Cryptography.Pkcs
    $archive = [IO.Compression.ZipFile]::OpenRead($Package)
    try {
        $entry = $archive.GetEntry('AppxSignature.p7x')
        if (!$entry -or $entry.Length -lt 5 -or $entry.Length -gt 1MB) { throw 'MSIX has no bounded signature entry.' }
        $contents = [IO.MemoryStream]::new()
        try {
            $stream = $entry.Open()
            try { $stream.CopyTo($contents) } finally { $stream.Dispose() }
            $bytes = $contents.ToArray()
        } finally { $contents.Dispose() }
        if ([Text.Encoding]::ASCII.GetString($bytes, 0, 4) -cne 'PKCX') { throw 'The MSIX signature header is invalid.' }
        $cms = [Security.Cryptography.Pkcs.SignedCms]::new()
        $cms.Decode([byte[]]$bytes[4..($bytes.Length - 1)])
        if ($cms.SignerInfos.Count -ne 1 -or $cms.SignerInfos[0].Certificate.Thumbprint -cne $Thumbprint) {
            throw 'The verified package is not signed by the exact fixture leaf.'
        }
    } finally { $archive.Dispose() }
}

$paths = [Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)
$localAppData = [Environment]::GetFolderPath('LocalApplicationData')

function Get-FixtureRegistration([string] $Version) {
    $items = @(Get-AppxPackage -Name $name)
    if ($items.Count -ne 1) { throw "Expected one registered fixture package for $Version." }
    $package = $items[0]
    $familyPattern = '^' + [regex]::Escape($name) + '_[a-z0-9]{13}$'
    if ($package.Name -cne $name -or $package.Publisher -cne $publisher -or
        $package.Architecture.ToString() -ine $architecture -or "$($package.Version)" -cne $Version -or
        $package.PackageFamilyName -cnotmatch $familyPattern -or $package.IsDevelopmentMode -or
        !$package.InstallLocation -or $package.PackageFullName -cne
        "$($name)_$($Version)_$($architecture)__$($package.PackageFamilyName.Split('_')[-1])") {
        throw "The deployed package registration does not match $name, $Version, $architecture and its publisher."
    }
    $null = $paths.Add((Join-Path $package.InstallLocation 'MsixLifecycleProbe.exe'))
    return $package
}

function Invoke-FixtureActivation([object] $Registration, [string] $Kind) {
    $marker = Join-Path $fixture "$Kind.pid"
    if (Test-Path -LiteralPath $marker) { Remove-Item -LiteralPath $marker -Force }
    $start = [Diagnostics.ProcessStartInfo]::new((Get-Process -Id $PID).Path)
    $start.UseShellExecute = $false
    $start.CreateNoWindow = $true
    $start.RedirectStandardOutput = $true
    $start.RedirectStandardError = $true
    $arguments = @('-NoProfile', '-NonInteractive', '-STA', '-File', $PSCommandPath, '-Activation', $Kind,
        '-RuntimeIdentifier', $RuntimeIdentifier, '-Nonce', $Nonce, '-PublisherId', $Registration.PackageFamilyName.Split('_')[-1])
    foreach ($argument in $arguments) { $start.ArgumentList.Add($argument) }
    $helper = [Diagnostics.Process]::Start($start)
    try {
        $stdout = $helper.StandardOutput.ReadToEndAsync()
        $stderr = $helper.StandardError.ReadToEndAsync()
        if (!$helper.WaitForExit(20000)) {
            $helper.Kill()
            $null = $helper.WaitForExit(5000)
            throw "The $Kind AppX activation manager timed out."
        }
        $output = $stdout.WaitAsync([TimeSpan]::FromSeconds(5)).GetAwaiter().GetResult()
        $errors = $stderr.WaitAsync([TimeSpan]::FromSeconds(5)).GetAwaiter().GetResult()
        if ($helper.ExitCode -ne 0) { throw "AppX $Kind activation failed ($($helper.ExitCode)). $output $errors" }
    } finally { $helper.Dispose() }
    $processId = 0
    if (![int]::TryParse((Get-Content -LiteralPath $marker -Raw), [ref]$processId) -or $processId -le 0) {
        throw "AppX $Kind activation did not report a valid process."
    }
    $state = Join-Path $localAppData "Packages/$($Registration.PackageFamilyName)/LocalState"
    $resultFile = Join-Path $state "probe-$processId.json"
    $errorFile = Join-Path $state "probe-$processId.error"
    $deadline = [Diagnostics.Stopwatch]::StartNew()
    while (!(Test-Path -LiteralPath $resultFile -PathType Leaf)) {
        if (Test-Path -LiteralPath $errorFile -PathType Leaf) {
            throw "The packaged $Kind probe failed: $(Get-Content -LiteralPath $errorFile -Raw)"
        }
        if ($deadline.Elapsed.TotalSeconds -ge 55) { throw "The packaged $Kind probe returned no frontend result." }
        Start-Sleep -Milliseconds 100
    }
    $result = Get-Content -LiteralPath $resultFile -Raw | ConvertFrom-Json
    if ($result.Family -cne $Registration.PackageFamilyName -or $result.FullName -cne $Registration.PackageFullName -or
        $result.ApplicationId -cne "$($Registration.PackageFamilyName)!App" -or
        $result.Version -cne "$($Registration.Version)" -or $result.Architecture -cne $architecture -or
        $result.ProcessId -ne $processId -or $result.State -cnotmatch '^[0-9a-f]{32}$') {
        throw "The packaged $Kind process did not report the expected PID, package identity, version, architecture and state."
    }
    $process = Get-Process -Id $processId -ErrorAction SilentlyContinue
    if ($process) {
        try {
            if ($paths.Contains($process.Path) -and !$process.WaitForExit(5000)) { throw "The packaged $Kind process did not exit." }
        } finally { $process.Dispose() }
    }
    Remove-Item -LiteralPath $resultFile -Force
    return $result
}

$thumbprint = $null
$trustAdded = $false
$family = $null
$failure = $null
$cleanupErrors = [Collections.Generic.List[string]]::new()
$contractErrors = [Collections.Generic.List[string]]::new()
try {
    $certificateOptions = @{
        Type = 'Custom'
        Subject = $publisher
        CertStoreLocation = 'Cert:\CurrentUser\My'
        KeyAlgorithm = 'RSA'
        KeyLength = 2048
        HashAlgorithm = 'SHA256'
        KeyExportPolicy = 'NonExportable'
        KeyUsage = 'DigitalSignature'
        TextExtension = @('2.5.29.37={text}1.3.6.1.5.5.7.3.3', '2.5.29.19={text}')
        NotAfter = [DateTime]::Now.AddHours(2)
    }
    $leaf = New-SelfSignedCertificate @certificateOptions
    try { $thumbprint = $leaf.Thumbprint }
    finally { if ($leaf -is [IDisposable]) { $leaf.Dispose() } }
    if ($thumbprint -cnotmatch '^[A-F0-9]{40}$') { throw 'The fixture signing leaf has an invalid thumbprint.' }
    $privatePath = "Cert:\CurrentUser\My\$thumbprint"
    $trustPath = "Cert:\LocalMachine\TrustedPeople\$thumbprint"
    if (Test-Path -LiteralPath $trustPath) { throw 'Refusing to overwrite an existing Trusted People entry.' }
    $certificate = Get-Item -LiteralPath $privatePath
    try {
        if ($certificate.Subject -cne $publisher -or !$certificate.HasPrivateKey) { throw 'The fixture signing leaf is invalid.' }
        foreach ($package in $packages.Values) {
            & $signTool sign /fd SHA256 /s My /sha1 $thumbprint $package
        }
        $public = [Security.Cryptography.X509Certificates.X509Certificate2]::new(
            $certificate.Export([Security.Cryptography.X509Certificates.X509ContentType]::Cert))
        $store = [Security.Cryptography.X509Certificates.X509Store]::new('TrustedPeople', 'LocalMachine')
        try {
            $openFlags = [Security.Cryptography.X509Certificates.OpenFlags]::ReadWrite -bor
                [Security.Cryptography.X509Certificates.OpenFlags]::OpenExistingOnly
            $store.Open($openFlags)
            $trustAdded = $true
            $store.Add($public)
        } finally {
            $store.Dispose()
            $public.Dispose()
        }
    } finally { $certificate.Dispose() }
    if (!(Test-Path -LiteralPath $trustPath) -or (Get-Item -LiteralPath $trustPath).HasPrivateKey) {
        throw 'The disposable guest trust entry is missing or unexpectedly has a private key.'
    }
    foreach ($package in $packages.Values) { Confirm-FixtureSignature $package $thumbprint }
    Write-Output "PASS: $RuntimeIdentifier signed packages verify against the exact fixture leaf."

    Add-AppxPackage -Path $packages[$versions[0]] -ErrorAction Stop
    $initial = Get-FixtureRegistration $versions[0]
    $family = $initial.PackageFamilyName
    $before = Invoke-FixtureActivation $initial 'launch'
    if (@($before.Links).Count -or @($before.Files).Count) { throw 'Plain launch delivered unexpected activation data.' }

    Add-AppxPackage -Path $packages[$versions[1]] -ErrorAction Stop
    $upgraded = Get-FixtureRegistration $versions[1]
    if ($upgraded.PackageFamilyName -cne $family -or $upgraded.PackageFullName -ceq $initial.PackageFullName) {
        throw 'The upgrade did not replace the first version in the same package family.'
    }
    $after = Invoke-FixtureActivation $upgraded 'launch'
    if ($after.State -cne $before.State -or @($after.Links).Count -or @($after.Files).Count) {
        throw 'The upgraded AppX launch did not preserve the exact private LocalState or returned unexpected activation data.'
    }

    Set-Content -LiteralPath $document -Value 'Private Sharpite MSIX activation fixture.'
    foreach ($kind in 'protocol', 'file') {
        try {
            $observed = Invoke-FixtureActivation $upgraded $kind
            if ($observed.State -cne $before.State) { throw 'Activation lost the package LocalState.' }
            if ($kind -eq 'protocol' -and (@($observed.Links).Count -ne 1 -or $observed.Links[0] -cne $uri -or @($observed.Files).Count)) {
                throw 'The sample MSIX protocol contract did not deliver the exact URI to the generated frontend.'
            }
            if ($kind -eq 'file' -and (@($observed.Files).Count -ne 1 -or $observed.Files[0] -ine $document -or @($observed.Links).Count)) {
                throw 'The MSIX file contract did not deliver the exact fixture document as one path.'
            }
            Write-Output "PASS: $RuntimeIdentifier packaged $kind contract delivered one exact target."
        } catch { $contractErrors.Add("$($kind): $($_.Exception.Message)") }
    }
} catch { $failure = $_ }
finally {
    try {
        foreach ($process in @(Get-Process -Name MsixLifecycleProbe -ErrorAction SilentlyContinue)) {
            try {
                if ($paths.Contains($process.Path) -and !$process.HasExited) {
                    $process.Kill()
                    if (!$process.WaitForExit(5000)) { throw 'An owned fixture process did not stop.' }
                }
            } finally { $process.Dispose() }
        }
    } catch { $cleanupErrors.Add($_.Exception.Message) }
    try {
        foreach ($installed in @(Get-AppxPackage -Name $name)) {
            if ($installed.Name -cne $name -or $installed.Publisher -cne $publisher -or
                $installed.PackageFamilyName -cnotmatch ('^' + [regex]::Escape($name) + '_[a-z0-9]{13}$')) {
                throw 'Refusing to remove a package outside the exact fixture identity.'
            }
            Remove-AppxPackage -Package $installed.PackageFullName -ErrorAction Stop
        }
        if (Get-AppxPackage -Name $name) { throw 'The fixture package remained registered after cleanup.' }
        if ($family) {
            $state = Join-Path $localAppData "Packages/$family/LocalState/fixture-state.txt"
            for ($attempt = 0; $attempt -lt 20 -and (Test-Path -LiteralPath $state); $attempt++) {
                Start-Sleep -Milliseconds 250
            }
            if (Test-Path -LiteralPath $state) { throw 'The OS retained fixture LocalState after removal.' }
        }
    } catch { $cleanupErrors.Add($_.Exception.Message) }
    if ($thumbprint -cmatch '^[A-F0-9]{40}$') {
        try {
            if ($trustAdded -and (Test-Path -LiteralPath $trustPath)) { Remove-Item -LiteralPath $trustPath -Force }
            if ($trustAdded -and (Test-Path -LiteralPath $trustPath)) { throw 'The fixture Trusted People leaf remained after cleanup.' }
        } catch { $cleanupErrors.Add($_.Exception.Message) }
        try {
            if (Test-Path -LiteralPath $privatePath) { Remove-Item -LiteralPath $privatePath -DeleteKey -Force }
            if (Test-Path -LiteralPath $privatePath) { throw 'The fixture signing leaf remained after cleanup.' }
        } catch { $cleanupErrors.Add($_.Exception.Message) }
    }
}
foreach ($errorMessage in $cleanupErrors) { Write-Warning $errorMessage }
if ($failure) { throw $failure }
if ($cleanupErrors.Count) { throw 'The disposable MSIX fixture did not clean up exactly.' }
Write-Output "PASS: $RuntimeIdentifier signed MSIX install, AUMID launch, upgrade, exact LocalState preservation and removal."
if ($contractErrors.Count) { throw ($contractErrors -join [Environment]::NewLine) }
