#Requires -Version 7.3
param([switch] $BuildOnly, [string] $RuntimeIdentifier, [string] $NativeAdapterDirectory)
$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
. "$PSScriptRoot/smoke.ps1"
$root = Split-Path $PSScriptRoot -Parent
$probe = Join-Path $root "artifacts/desktop-paths-$([Guid]::NewGuid().ToString('N'))"
New-Item -ItemType Directory -Path "$probe/frontend", "$probe/tools" | Out-Null
$project = Join-Path $probe 'DesktopPathsProbe.csproj'
Copy-Item "$root/samples/Sharpite.Demo/Sharpite.Demo.csproj" $project
$windowsTarget = if ($RuntimeIdentifier) { $RuntimeIdentifier.StartsWith('win-') } else { $IsWindows }
$suffix = if ($windowsTarget) { '.exe' }
Set-Content -LiteralPath "$probe/tools/catalog-info$suffix" -Value 'packaged helper contents' -NoNewline
Set-Content "$probe/Program.cs" @'
using System.Runtime.InteropServices;
using Sharpite;
using Sharpite.Samples;

const string ridArgument = "--expect-rid=";
var expectedRid = args.FirstOrDefault(value => value.StartsWith(ridArgument, StringComparison.Ordinal))?[ridArgument.Length..];
if (expectedRid is not null && RuntimeInformation.RuntimeIdentifier != expectedRid)
    throw new PlatformNotSupportedException($"Expected {expectedRid}, got {RuntimeInformation.RuntimeIdentifier}.");

using var app = SharpiteApp.CreateBuilder(args)
    .Identity("org.sharpite.probe.paths." + Guid.NewGuid().ToString("N"), "Desktop paths probe")
    .CaptureFrontendErrors()
    .MainWindow(window => window.AllowDesktop(DesktopAccess.Paths | DesktopAccess.AppInfo))
    .Window("peer", window => window.Navigate("/?peer"))
    .Build();
Environment.ExitCode = 1;
using var smoke = new SmokeTest(TimeProvider.System, 45, error =>
{
    if (error is null)
    {
        Console.WriteLine("PASS: desktop paths, packaged sidecar resolution and local window grant");
        Console.WriteLine("PASS: the granted page read the Sharpite framework version and the ungranted peer was denied");
        Console.WriteLine("PASS: desktop lexical paths matched native syntax without granting paths to the peer");
        Environment.ExitCode = 0;
    }
    else Console.Error.WriteLine(error);
    app.Quit();
});
Probe.App = app;
Probe.Smoke = smoke;
app.Error += error =>
{
    if (error.Source is "frontend" or "callback" or "native" or "webview") smoke.Fail($"{error.Source}: {error.Message}");
};
smoke.Begin("path and sidecar resolution from two windows");
app.Run();

/// <summary>Checks host paths against the published app files and the granted window's results.</summary>
public static class Probe
{
    internal static SharpiteApp App = null!;
    internal static SmokeTest Smoke = null!;
    private static readonly TaskCompletionSource peer = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>Records denial to the window without Paths access.</summary>
    [JsFunction]
    public static void PeerDenied() => peer.TrySetResult();

    /// <summary>Compares the generated calls with the physical publish layout and host API.</summary>
    [JsFunction]
    public static async Task Verify(string sidecar, string resource, string? appCache, string? downloads, string frameworkVersion,
        string resolvedWorkingPath)
    {
        await peer.Task.WaitAsync(TimeSpan.FromSeconds(15));
        var executable = OperatingSystem.IsWindows() ? "catalog-info.exe" : "catalog-info";
        var expected = Path.Combine(AppContext.BaseDirectory, "sidecars", executable);
        var paths = App.Paths;
        if (sidecar != expected || App.ResolveSidecar("catalog-info") != expected ||
            File.ReadAllText(expected) != "packaged helper contents")
            throw new InvalidOperationException("The generated sidecar path did not find the packaged helper.");
        if (paths.Resource != resource || resource != Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory) ||
            appCache != paths.AppCache || downloads != paths.Downloads)
            throw new InvalidOperationException("The generated path metadata did not match the host.");
        if (frameworkVersion != SharpiteApp.FrameworkVersion || string.IsNullOrWhiteSpace(frameworkVersion) || frameworkVersion.Contains('+'))
            throw new InvalidOperationException("The generated framework version did not match the host release version.");
        if (resolvedWorkingPath != Path.Combine(Environment.CurrentDirectory, "report.md"))
            throw new InvalidOperationException("The generated path did not resolve from the host working directory.");
        if (paths.Cache is null || paths.AppCache is null || !Path.IsPathFullyQualified(paths.Cache) ||
            Path.GetDirectoryName(Path.GetDirectoryName(paths.AppCache)) != paths.Cache)
            throw new InvalidOperationException("The app cache did not resolve under its native user cache root.");
        if (OperatingSystem.IsLinux() &&
            (paths.Cache != Environment.GetEnvironmentVariable("XDG_CACHE_HOME") ||
             paths.Config != Environment.GetEnvironmentVariable("XDG_CONFIG_HOME") ||
             paths.Data != Environment.GetEnvironmentVariable("XDG_DATA_HOME") ||
             downloads != Environment.GetEnvironmentVariable("SHARPITE_EXPECT_DOWNLOADS")))
            throw new InvalidOperationException("The host did not use the isolated XDG configuration.");
        Smoke.Pass();
    }

    /// <summary>Reports a frontend assertion failure.</summary>
    [JsFunction]
    public static void Failed(string message) => Smoke.Fail(message);
}
'@
Set-Content "$probe/frontend/index.html" '<!doctype html><meta charset="utf-8"><title>Desktop paths probe</title><script type="module" src="./check.js"></script>'
Set-Content "$probe/frontend/check.js" @'
import { desktop, failed, peerDenied, verify } from '/sharpite/bindings.js';
const paths = desktop.paths;
const denied = value => value.then(() => false, error => String(error).includes('forbidden'));
try {
  if (location.search === '?peer') {
    if (!await denied(paths.get()) || !await denied(paths.resolveSidecar('catalog-info')) ||
        !await denied(paths.normalize('notes/../report.md')))
      throw new Error('The peer unexpectedly had Paths access');
    if (!await denied(desktop.app.getFrameworkVersion()))
      throw new Error('The peer unexpectedly had AppInfo access');
    await peerDenied();
  } else {
    const sidecar = await paths.resolveSidecar('catalog-info');
    if (await paths.resolveSidecar('catalog-info.exe') !== sidecar)
      throw new Error('The Windows spelling did not resolve to the current platform helper');
    if (await paths.resolveSidecar('../outside').then(() => true, () => false))
      throw new Error('The sidecar resolver accepted a directory');
    const { resource, appCache, downloads } = await paths.get();
    const [separator, delimiter] = await Promise.all([paths.separator(), paths.delimiter()]);
    const windows = separator === '\\';
    const base = windows ? 'C:\\example' : '/example';
    const report = `notes${separator}report.md`;
    if (separator !== (windows ? '\\' : '/') || delimiter !== (windows ? ';' : ':') ||
        await paths.join(['notes', 'drafts', '..', 'report.md']) !== report ||
        await paths.normalize('notes//./drafts/../report.md') !== report ||
        await paths.resolve(['notes', '..', 'report.md'], base) !== `${base}${separator}report.md` ||
        await paths.dirname(report) !== 'notes' || await paths.basename(report, '.md') !== 'report' ||
        await paths.extname(report) !== 'md' || await paths.extname('.gitignore') !== null ||
        !await paths.isAbsolute(base) || await paths.isAbsolute(report)) {
        throw new Error('The generated path operations did not match native path syntax');
    }
    await verify(sidecar, resource, appCache, downloads, await desktop.app.getFrameworkVersion(),
        await paths.resolve(['missing-folder', '..', 'report.md']));
  }
} catch (error) {
  await failed(String(error?.stack ?? error));
}
'@
$output = "$probe/published"
$publish = @(if ($RuntimeIdentifier) { '-r'; $RuntimeIdentifier; '--self-contained'; 'true' })
if ($NativeAdapterDirectory) { $publish += "-p:_SpNative=$((Resolve-Path -LiteralPath $NativeAdapterDirectory).Path)" }
dotnet publish $project -c Release -o $output -m:1 -p:UseSharedCompilation=false -v:q "-p:SharpiteSidecarDirectory=$probe/tools" @publish
$exe = "$output/DesktopPathsProbe$suffix"
if (!(Test-Path -LiteralPath "$output/sidecars/catalog-info$suffix" -PathType Leaf)) {
    throw 'The publish did not copy the sidecar.'
}
if ($BuildOnly) { $exe; return }
$environment = @{}
if ($IsLinux) {
    $environment = @{
        XDG_CACHE_HOME = "$probe/xdg-cache"
        XDG_CONFIG_HOME = "$probe/xdg-config"
        XDG_DATA_HOME = "$probe/xdg-data"
        SHARPITE_EXPECT_DOWNLOADS = "$probe/Configured Downloads"
    }
    New-Item -ItemType Directory -Path $environment.XDG_CONFIG_HOME | Out-Null
    Set-Content -LiteralPath "$($environment.XDG_CONFIG_HOME)/user-dirs.dirs" -Value ('XDG_DOWNLOAD_DIR="{0}"' -f $environment.SHARPITE_EXPECT_DOWNLOADS)
}
$arguments = @(if ($RuntimeIdentifier) { "--expect-rid=$RuntimeIdentifier" })
Invoke-SharpiteSmoke $exe $arguments -Environment $environment -TimeoutSeconds 80
