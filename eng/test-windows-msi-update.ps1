#Requires -Version 7.3
[CmdletBinding()]
param(
    [Parameter(Mandatory)] [ValidateSet('x86', 'x64', 'arm64')] [string] $Architecture,
    [ValidateSet('msi', 'nsis')] [string] $Format = 'msi',
    [switch] $BuildOnly,
    [switch] $WithCiGuest
)
$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
$Format = $Format.ToLowerInvariant()
$Architecture = $Architecture.ToLowerInvariant()
if (!$IsWindows) { throw 'The Windows installer updater fixture requires Windows.' }
if ($BuildOnly.IsPresent -eq $WithCiGuest.IsPresent) { throw 'Choose exactly one of -BuildOnly or -WithCiGuest.' }
if ($WithCiGuest -and ($env:GITHUB_ACTIONS -cne 'true' -or $env:SHARPITE_CI_RUNNER -cne 'github-hosted' -or
    $env:RUNNER_ENVIRONMENT -cne 'github-hosted' -or $env:RUNNER_OS -cne 'Windows' -or
    $env:GITHUB_REPOSITORY -cne 'ShadowNineX/Sharpite' -or $env:GITHUB_EVENT_NAME -cnotin 'push', 'workflow_dispatch')) {
    throw 'This fixture installs packages only on a disposable GitHub-hosted Windows runner.'
}
$root = (Resolve-Path "$PSScriptRoot/..").Path
$nonce = [Guid]::NewGuid().ToString('N')
$appId = "org.sharpite.${Format}update.$nonce"
$fixture = Join-Path $root "artifacts/windows-$Format-update-$Architecture-$nonce"
New-Item -ItemType Directory -Path "$fixture/frontend" -Force | Out-Null
$project = Join-Path $fixture 'InstallerUpdateProbe.csproj'
Set-Content -LiteralPath $project @'
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <OutputType>Exe</OutputType>
    <TargetFramework>net11.0</TargetFramework>
    <AssemblyName>Sharpite.Tests</AssemblyName>
    <IncludeSourceRevisionInInformationalVersion>false</IncludeSourceRevisionInInformationalVersion>
    <SharpiteWindowsUpdater>true</SharpiteWindowsUpdater>
  </PropertyGroup>
  <ItemGroup>
    <ProjectReference Include="../../src/Sharpite/Sharpite.csproj" />
  </ItemGroup>
  <Import Project="../../src/Sharpite.Build/Sharpite.targets" />
</Project>
'@
Set-Content -LiteralPath "$fixture/Program.cs" @'
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Globalization;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Sharpite;

if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
Probe.Run(args);

/// <summary>Exercises the installed app and its replacement.</summary>
[SupportedOSPlatform("windows")]
public static class Probe
{
    private static SharpiteApp app = null!;
    private static string directory = null!, target = null!, packageName = null!;
    private static WindowsInstallerKind kind;
    private static bool first;
    private static int checkedPage;
    private static readonly TaskCompletionSource<string> Result = new(TaskCreationOptions.RunContinuationsAsynchronously);

    internal static void Run(string[] args)
    {
        if (args is not [var work, var id, var expectedTarget, var format, "path with spaces", "", "quoted \"word\"", @"C:\backslash folder\"] ||
            !Path.GetFullPath(work).Equals(Environment.CurrentDirectory, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("The apphost arguments, working directory or architecture changed.");
        (kind, packageName) = format switch
        {
            "msi" => (WindowsInstallerKind.Msi, "second.msi"),
            "nsis" => (WindowsInstallerKind.Exe, "second.exe"),
            _ => throw new InvalidOperationException("Unexpected installer format.")
        };
        var architecture = RuntimeInformation.ProcessArchitecture.ToString().ToLowerInvariant();
        if (expectedTarget != $"win-{architecture}-{Path.GetExtension(packageName)[1..]}")
            throw new InvalidOperationException("The apphost architecture or package target changed.");
        directory = work;
        target = expectedTarget;
        var version = Assembly.GetEntryAssembly()!.GetCustomAttribute<AssemblyInformationalVersionAttribute>()!.InformationalVersion;
        first = version == "1.0.0";
        if (!first && version != "1.1.0") throw new InvalidOperationException("Unexpected installed app version.");
        if (!first) Marker("replacement-pid", Environment.ProcessId.ToString(CultureInfo.InvariantCulture));
        var builder = SharpiteApp.CreateBuilder(args).Identity(id, "Sharpite installer updater probe", version)
            .UseSingleInstance().AddStore("prefs").MainWindow(w => w.Profile("updater").Size(500, 300));
        if (first) builder.Services.AddHostedService<ShutdownProbe>();
        using var desktop = builder.Build();
        app = desktop;
        Environment.ExitCode = 1;
        app.Error += error => Fail(error.Source + ": " + error.Message);
        app.Run();

        if (first)
        {
            Marker("result-path", Result.Task.WaitAsync(TimeSpan.FromSeconds(5)).GetAwaiter().GetResult());
            Environment.ExitCode = 0;
        }
    }

    /// <summary>Indicates whether this is the original installation.</summary>
    [JsFunction] public static bool IsFirst() => first;

    /// <summary>Checks profile storage and starts the signed update or completes the relaunched app.</summary>
    [JsFunction] public static void PageReady(bool profileKept)
    {
        if (Interlocked.Exchange(ref checkedPage, 1) != 0) return;
        if (!profileKept) { Fail("The WebView2 profile marker was missing."); return; }
        if (first)
        {
            _ = Task.Run(ApplyAsync);
        }
        else
        {
            if (app.GetStore("prefs").Read("done")?.GetBoolean() != true)
            {
                Fail("App data did not survive the upgrade.");
                return;
            }
            Marker("replacement-ready", app.Info.Version);
            Environment.ExitCode = 0;
            app.Quit();
        }
    }

    /// <summary>Records a fixture failure and closes the app.</summary>
    [JsFunction] public static void Fail(string message)
    {
        Marker(first ? "original-error" : "replacement-error", message);
        Environment.ExitCode = 1;
        app.Quit();
    }

    private static async Task ApplyAsync()
    {
        try
        {
            if (app.GetWindowsInstallerUpdateTarget(kind) != target)
                throw new InvalidOperationException("The architecture-specific Windows updater helper is missing.");
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(70));
            using var publisher = ECDsa.Create(ECCurve.NamedCurves.nistP256);
            using var rootKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
            using var leafKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
            var now = DateTimeOffset.UtcNow;
            var authority = new CertificateRequest("CN=Sharpite disposable installer fixture root", rootKey, HashAlgorithmName.SHA256);
            authority.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
            authority.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.KeyCertSign, true));
            using var root = authority.CreateSelfSigned(now.AddMinutes(-5), now.AddHours(1));
            var leaf = new CertificateRequest("CN=localhost", leafKey, HashAlgorithmName.SHA256);
            var names = new SubjectAlternativeNameBuilder();
            names.AddIpAddress(IPAddress.Loopback);
            leaf.CertificateExtensions.Add(names.Build());
            leaf.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(new OidCollection { new("1.3.6.1.5.5.7.3.1") }, true));
            using var issued = leaf.Create(root, now.AddMinutes(-5), now.AddMinutes(30), RandomNumberGenerator.GetBytes(16));
            using var joined = issued.CopyWithPrivateKey(leafKey);
            // Schannel needs a temporary user key container. TLS trust stays inside this HttpClient.
            using var certificate = LoadServerCertificate(joined.Export(X509ContentType.Pkcs12));
            using var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            var address = new Uri($"https://127.0.0.1:{((IPEndPoint)listener.LocalEndpoint).Port}/");
            var path = Path.Combine(directory, packageName);
            string digest;
            long length;
            await using (var file = File.OpenRead(path))
            {
                length = file.Length;
                digest = Convert.ToHexStringLower(await SHA256.HashDataAsync(file, timeout.Token));
            }
            var manifest = new UpdateManifest(1, app.Info.Id, target, "1.1.0", new Uri(address, packageName).AbsoluteUri,
                length, digest, null).Sign(publisher);
            var serving = ServeAsync(listener, certificate, path, manifest, timeout.Token);
            using var http = new HttpClient(new SocketsHttpHandler
            {
                UseProxy = false,
                AllowAutoRedirect = false,
                SslOptions = new()
                {
                    CertificateChainPolicy = new()
                    {
                        TrustMode = X509ChainTrustMode.CustomRootTrust,
                        RevocationMode = X509RevocationMode.NoCheck,
                        CustomTrustStore = { root }
                    }
                }
            });
            try
            {
                var updater = new AppUpdater(app.Info.Id, target, app.Info.Version, new Uri(address, "release.json"),
                    publisher.ExportSubjectPublicKeyInfoPem(), http);
                var update = await updater.CheckAsync(timeout.Token) ?? throw new InvalidOperationException("The signed release was missing.");
                using var marker = System.Text.Json.JsonDocument.Parse("true");
                app.GetStore("prefs").Write("done", marker.RootElement);
                var result = await app.ApplyWindowsInstallerUpdateAsync(update, kind, cancellationToken: timeout.Token);
                await serving;
                Result.SetResult(result);
            }
            catch
            {
                await timeout.CancelAsync();
                try { await serving; }
                catch (Exception ex) when (ex is IOException or OperationCanceledException or System.Security.Authentication.AuthenticationException) { }
                throw;
            }
        }
        catch (Exception ex)
        {
            Result.TrySetException(ex);
            Fail($"{ex.GetType().Name}: {ex.Message}");
        }
    }

    private static X509Certificate2 LoadServerCertificate(byte[] pfx)
    {
        try { return X509CertificateLoader.LoadPkcs12(pfx, null, X509KeyStorageFlags.UserKeySet); }
        finally { CryptographicOperations.ZeroMemory(pfx); }
    }

    private static async Task ServeAsync(TcpListener listener, X509Certificate2 certificate, string path,
        byte[] manifest, CancellationToken token)
    {
        foreach (var route in new[] { "release.json", packageName })
        {
            using var peer = await listener.AcceptTcpClientAsync(token);
            await using var tls = new SslStream(peer.GetStream());
            await tls.AuthenticateAsServerAsync(new SslServerAuthenticationOptions { ServerCertificate = certificate }, token);
            using var header = new MemoryStream();
            var next = new byte[1];
            uint suffix = 0;
            while (header.Length < 8192 && suffix != 0x0d0a0d0a)
            {
                if (await tls.ReadAsync(next, token) != 1) throw new IOException("Incomplete fixture request.");
                header.WriteByte(next[0]);
                suffix = (suffix << 8) | next[0];
            }
            if (suffix != 0x0d0a0d0a || !Encoding.ASCII.GetString(header.ToArray()).StartsWith($"GET /{route} HTTP/1.1\r\n",
                StringComparison.Ordinal)) throw new IOException("Unexpected fixture request.");
            await using Stream content = route == "release.json" ? new MemoryStream(manifest) : File.OpenRead(path);
            var response = $"HTTP/1.1 200 OK\r\nContent-Type: application/octet-stream\r\nContent-Length: {content.Length}\r\nConnection: close\r\n\r\n";
            await tls.WriteAsync(Encoding.ASCII.GetBytes(response), token);
            await content.CopyToAsync(tls, token);
            await tls.FlushAsync(token);
        }
    }

    private static void Marker(string name, string value)
    {
        var path = Path.Combine(directory, name);
        File.WriteAllText(path + ".tmp", value);
        File.Move(path + ".tmp", path, overwrite: true);
    }

    private sealed class ShutdownProbe : IHostedService, IDisposable
    {
        public ShutdownProbe() { }
        public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;
        public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
        public void Dispose() => Marker("original-disposed", Environment.ProcessId.ToString(CultureInfo.InvariantCulture));
    }
}
'@
Set-Content -LiteralPath "$fixture/frontend/index.html" @'
<!doctype html><meta charset="utf-8"><title>Installer update probe</title>
<script type="module">
import {fail, isFirst, pageReady} from './sharpite/bindings.js';
try {
  if (await isFirst()) localStorage.setItem('update-profile', 'preserve');
  await pageReady(localStorage.getItem('update-profile') === 'preserve');
} catch (error) { await fail(String(error)); }
</script>
'@

$entry = 'Sharpite.Tests.exe'
$extension = if ($Format -eq 'msi') { 'msi' } else { 'exe' }
$upgradeCode = [Guid]::NewGuid()
$cliDirectory = Join-Path $fixture 'cli'
dotnet build "$root/src/Sharpite.Cli/Sharpite.Cli.csproj" -c Release -o $cliDirectory -p:UseSharedCompilation=false -v:q
$cli = Join-Path $cliDirectory 'Sharpite.Cli.dll'
$config = Join-Path $fixture 'installer.json'
$manifest = @{
    id = $appId; name = "Sharpite $Format update $nonce"; publisher = 'Sharpite Test Publisher'
    executable = $entry; scope = 'currentUser'; upgradeCode = $upgradeCode.ToString('D')
}
foreach ($phase in @{ name = 'first'; version = '1.0.0' }, @{ name = 'second'; version = '1.1.0' }) {
    $publish = Join-Path $fixture "publish-$($phase.name)"
    dotnet publish $project -c Release -r "win-$Architecture" --self-contained true -o $publish -p:UseSharedCompilation=false "-p:Version=$($phase.version)" -v:q
    Set-Content -LiteralPath (Join-Path $publish "only-$($phase.name).txt") -Value $phase.version
    $manifest.version = $phase.version
    if ($Format -eq 'nsis' -and $phase.name -eq 'second') {
        # The generic EXE updater launches the signed package without installer-specific arguments.
        Set-Content -LiteralPath (Join-Path $fixture 'unattended-update.nsh') -Encoding utf8 -Value 'SilentInstall silent'
        $manifest.nsis = @{ installerHooks = 'unattended-update.nsh' }
    }
    $manifest | ConvertTo-Json | Set-Content -LiteralPath $config -Encoding utf8
    dotnet $cli bundle $Format --input $publish --manifest $config --output (Join-Path $fixture "$($phase.name).$extension")
}
function Read-MsiProducts {
    Add-Type -TypeDefinition @'
using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
public static class SharpiteMsiUpdateInfo
{
    [DllImport("msi.dll", CharSet = CharSet.Unicode)]
    private static extern uint MsiOpenDatabase(string path, IntPtr mode, out uint database);
    [DllImport("msi.dll", CharSet = CharSet.Unicode)]
    private static extern uint MsiDatabaseOpenView(uint database, string query, out uint view);
    [DllImport("msi.dll")]
    private static extern uint MsiViewExecute(uint view, uint record);
    [DllImport("msi.dll")]
    private static extern uint MsiViewFetch(uint view, out uint record);
    [DllImport("msi.dll", CharSet = CharSet.Unicode)]
    private static extern uint MsiRecordGetString(uint record, uint field, StringBuilder value, ref uint length);
    [DllImport("msi.dll")]
    private static extern uint MsiCloseHandle(uint handle);
    [DllImport("msi.dll", CharSet = CharSet.Unicode)]
    public static extern int MsiQueryProductState(string product);

    public static Guid ReadCode(string path, bool upgrade)
    {
        uint database = 0, view = 0, record = 0;
        try
        {
            Check(MsiOpenDatabase(path, IntPtr.Zero, out database)); // MSIDBOPEN_READONLY
            var property = upgrade ? "UpgradeCode" : "ProductCode";
            Check(MsiDatabaseOpenView(database,
                "SELECT \u0060Value\u0060 FROM \u0060Property\u0060 WHERE \u0060Property\u0060 = '" + property + "'", out view));
            Check(MsiViewExecute(view, 0));
            Check(MsiViewFetch(view, out record));
            var text = new StringBuilder(64);
            uint size = (uint)text.Capacity;
            Check(MsiRecordGetString(record, 1, text, ref size));
            return Guid.Parse(text.ToString());
        }
        finally
        {
            if (record != 0) MsiCloseHandle(record);
            if (view != 0) MsiCloseHandle(view);
            if (database != 0) MsiCloseHandle(database);
        }
    }

    private static void Check(uint status)
    {
        if (status != 0) throw new InvalidDataException("Reading the fixture MSI identity failed: " + status);
    }
}
'@
    $codes = @{}
    foreach ($phase in 'first', 'second') {
        $package = Join-Path $fixture "$phase.msi"
        if ([SharpiteMsiUpdateInfo]::ReadCode($package, $true) -ne $upgradeCode) {
            throw "The $phase MSI has the wrong UpgradeCode."
        }
        $codes[$phase] = [SharpiteMsiUpdateInfo]::ReadCode($package, $false).ToString('B')
    }
    if ($codes.first -eq $codes.second) { throw 'The two versions have the same MSI ProductCode.' }
    return $codes
}
if ($Format -eq 'msi') { $products = Read-MsiProducts }
Write-Host "PASS: built the two $Architecture per-user $Format update fixtures under $fixture"
if ($BuildOnly) { return }

function Invoke-ProbeSetup([string] $File, [string[]] $Arguments, [string] $Description, [int[]] $AllowedExitCodes) {
    $start = [Diagnostics.ProcessStartInfo]::new($File)
    $start.UseShellExecute = $false
    foreach ($arg in $Arguments) { $start.ArgumentList.Add($arg) }
    $process = [Diagnostics.Process]::Start($start)
    try {
        if (!$process.WaitForExit(90000)) { throw "$Description timed out. Fixture: $fixture" }
        if ($process.ExitCode -notin $AllowedExitCodes) { throw "$Description returned $($process.ExitCode). Fixture: $fixture" }
    } finally { $process.Dispose() }
}

function Invoke-ProbeMsi([string] $Action, [string] $Phase, [int[]] $AllowedExitCodes) {
    $target = if ($Action -eq '/i') { Join-Path $fixture "$Phase.msi" } else { $products[$Phase] }
    $arguments = @($Action, $target, '/qn', '/norestart', '/l*v',
        (Join-Path $fixture "msi-$($Action.TrimStart('/'))-$Phase.log"))
    Invoke-ProbeSetup (Join-Path $env:SystemRoot 'System32/msiexec.exe') $arguments 'Windows Installer' $AllowedExitCodes
}

function Get-ProbeNsisVersion {
    $view = if ($Architecture -eq 'x86') { 'Registry32' } else { 'Registry64' }
    $user = [Microsoft.Win32.RegistryKey]::OpenBaseKey('CurrentUser', $view)
    try {
        $key = $user.OpenSubKey("Software\Microsoft\Windows\CurrentVersion\Uninstall\Sharpite.NSIS.$appId")
        if (!$key) { return }
        try {
            $location = $key.GetValue('InstallLocation')
            if (!$location -or [IO.Path]::TrimEndingDirectorySeparator([IO.Path]::GetFullPath($location)) -ine $installed -or
                $key.GetValue('DisplayName') -cne $manifest.name) {
                throw 'The NSIS registration has an unexpected app directory or name.'
            }
            return $key.GetValue('DisplayVersion')
        } finally { $key.Dispose() }
    } finally { $user.Dispose() }
}

function Remove-ProbeInstaller {
    if ($Format -eq 'nsis') {
        if (Test-Path -LiteralPath $uninstaller -PathType Leaf) {
            Invoke-ProbeSetup $uninstaller @('/S') 'NSIS uninstaller' @(0)
        }
        # NSIS can detach its temporary uninstall process after the launcher exits.
        $deadline = [Diagnostics.Stopwatch]::StartNew()
        while ((Get-ProbeNsisVersion) -or (Test-Path -LiteralPath $image) -or (Test-Path -LiteralPath $uninstaller)) {
            if ($deadline.Elapsed.TotalSeconds -ge 60) { throw "NSIS uninstall left its registration or payload. Fixture: $fixture" }
            Start-Sleep -Milliseconds 100
        }
        return
    }

    $cleanupFailed = $false
    foreach ($phase in 'second', 'first') {
        if ([SharpiteMsiUpdateInfo]::MsiQueryProductState($products[$phase]) -notin 1, 5) { continue }
        try { Invoke-ProbeMsi '/x' $phase @(0, 1605, 1614) }
        catch { $cleanupFailed = $true; Write-Warning $_ }
    }
    if ($cleanupFailed) { throw "Could not remove a registered fixture package. Fixture: $fixture" }
    if (Test-Path -LiteralPath $image) { throw 'The fixture MSI uninstall left its installed apphost.' }
    foreach ($product in $products.Values) {
        if ([SharpiteMsiUpdateInfo]::MsiQueryProductState($product) -ne -1) { throw 'The fixture MSI uninstall left a product registration.' }
    }
}

function Wait-ProbeMarker([string] $Marker, [int] $Seconds) {
    $timer = [Diagnostics.Stopwatch]::StartNew()
    while ($timer.Elapsed.TotalSeconds -lt $Seconds) {
        foreach ($failure in 'original-error', 'replacement-error') {
            if (Test-Path -LiteralPath "$fixture/$failure") { throw (Get-Content -LiteralPath "$fixture/$failure" -Raw) }
        }
        if (Test-Path -LiteralPath $Marker -PathType Leaf) { return Get-Content -LiteralPath $Marker -Raw }
        Start-Sleep -Milliseconds 100
    }
    throw "Timed out waiting for $Marker. Fixture: $fixture"
}

function Stop-ReplacementProcess([string] $Marker, [string] $ExpectedImage) {
    if (!(Test-Path -LiteralPath $Marker -PathType Leaf)) { return }
    $probeId = 0
    if (![int]::TryParse((Get-Content -LiteralPath $Marker -Raw), [ref]$probeId) -or $probeId -le 0) { return }
    $replacement = Get-Process -Id $probeId -ErrorAction SilentlyContinue
    if (!$replacement) { return }
    try {
        if ($replacement.HasExited -or $replacement.MainModule.FileName -ine $ExpectedImage) { return }
        if ($replacement.WaitForExit(5000)) { return }
        $replacement.Kill($true)
        if (!$replacement.WaitForExit(5000)) { Write-Warning 'The fixture app did not stop after termination.' }
    } catch [InvalidOperationException] { }
    catch [System.ComponentModel.Win32Exception] { Write-Warning 'Could not inspect or stop the fixture process.' }
    finally { $replacement.Dispose() }
}

$localData = [Environment]::GetFolderPath('LocalApplicationData')
$installed = [IO.Path]::GetFullPath((Join-Path $localData $(if ($Format -eq 'nsis') { "Programs/$appId" } else { $appId })))
$image = Join-Path $installed $entry
$uninstaller = Join-Path $installed 'uninstall.exe'
if (Test-Path -LiteralPath $installed) { throw 'The generated fixture directory already exists.' }
if ($Format -eq 'nsis') {
    if (Get-ProbeNsisVersion) { throw 'The generated NSIS fixture is already registered.' }
} else {
    foreach ($product in $products.Values) {
        if ([SharpiteMsiUpdateInfo]::MsiQueryProductState($product) -ne -1) { throw 'A generated fixture product is already registered.' }
    }
}
try {
    if ($Format -eq 'nsis') {
        Invoke-ProbeSetup (Join-Path $fixture 'first.exe') @('/S') 'NSIS setup' @(0)
        if ((Get-ProbeNsisVersion) -cne '1.0.0') { throw 'NSIS did not register the original installation.' }
    } else {
        Invoke-ProbeMsi '/i' 'first' @(0)
        if ([SharpiteMsiUpdateInfo]::MsiQueryProductState($products.first) -ne 5) { throw 'Windows Installer did not register the original installation.' }
    }
    if (!(Test-Path -LiteralPath "$installed/only-first.txt") -or (Test-Path -LiteralPath "$installed/only-second.txt")) {
        throw "The first $Format did not install its expected payload. Fixture: $fixture"
    }
    $start = [Diagnostics.ProcessStartInfo]::new($image)
    $start.UseShellExecute = $false
    $start.WorkingDirectory = $fixture
    foreach ($arg in $fixture, $appId, "win-$Architecture-$extension", $Format, 'path with spaces', '', 'quoted "word"', 'C:\backslash folder\') {
        $start.ArgumentList.Add($arg)
    }
    $original = [Diagnostics.Process]::Start($start)
    try {
        $originalId = $original.Id
        if (!$original.WaitForExit(105000)) {
            $original.Kill($true)
            throw "The original installed app did not exit. Fixture: $fixture"
        }
        if ($original.ExitCode -ne 0) {
            if (Test-Path -LiteralPath "$fixture/original-error") { throw (Get-Content -LiteralPath "$fixture/original-error" -Raw) }
            throw "The original app exited $($original.ExitCode). Fixture: $fixture"
        }
    } finally { $original.Dispose() }
    if ((Wait-ProbeMarker "$fixture/original-disposed" 5) -ne "$originalId") { throw 'The original host did not dispose.' }
    $resultPath = Wait-ProbeMarker "$fixture/result-path" 5
    $result = (Wait-ProbeMarker $resultPath 110) | ConvertFrom-Json
    if ($result.stage -ne 'complete' -or $result.code -ne 0) {
        throw "$Format update reported $($result.stage) ($($result.code)). Fixture: $fixture"
    }
    if ((Wait-ProbeMarker "$fixture/replacement-ready" 45) -ne '1.1.0' -or
        (Wait-ProbeMarker "$fixture/replacement-pid" 5) -eq "$originalId") {
        throw "The replacement apphost did not launch a new ready process. Fixture: $fixture"
    }
    if (Test-Path -LiteralPath "$installed/only-first.txt") { throw "The $Format upgrade left the previous-version payload." }
    if (!(Test-Path -LiteralPath "$installed/only-second.txt")) { throw "The $Format upgrade did not install the new payload." }
    foreach ($name in $entry, 'Sharpite.Tests.dll') {
        if ((Get-FileHash -LiteralPath "$installed/$name").Hash -ne
            (Get-FileHash -LiteralPath "$fixture/publish-second/$name").Hash) {
            throw "The installed $name does not match the second $Format."
        }
    }
    if ($Format -eq 'nsis') {
        if ((Get-ProbeNsisVersion) -cne '1.1.0') { throw 'NSIS did not replace the first installation registration.' }
    } elseif ([SharpiteMsiUpdateInfo]::MsiQueryProductState($products.first) -ne -1 -or
        [SharpiteMsiUpdateInfo]::MsiQueryProductState($products.second) -ne 5) {
        throw 'Windows Installer did not replace the first product registration with the second.'
    }
} finally {
    Stop-ReplacementProcess "$fixture/replacement-pid" $image
    Remove-ProbeInstaller
}
Write-Host "PASS: signed loopback $($Format.ToUpperInvariant()) update relaunched the upgraded app with its original arguments, working directory and profile"
