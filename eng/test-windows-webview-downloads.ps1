#Requires -Version 7.3
param(
    [switch] $BuildOnly,
    [switch] $WithLocalProfile,
    [ValidateSet('win-x64', 'win-x86', 'win-arm64')] [string] $RuntimeIdentifier
)
$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
if (!$IsWindows -or (!$BuildOnly -and !$WithLocalProfile -and ($env:GITHUB_ACTIONS -cne 'true' -or
    $env:RUNNER_ENVIRONMENT -cne 'github-hosted'))) {
    throw 'Run this Windows browser probe with -WithLocalProfile, -BuildOnly or on a disposable GitHub-hosted desktop.'
}
. "$PSScriptRoot/smoke.ps1"
$root = Split-Path $PSScriptRoot -Parent
$rid = if ($RuntimeIdentifier) { $RuntimeIdentifier } else {
    [Runtime.InteropServices.RuntimeInformation]::RuntimeIdentifier
}
$cache = if ($env:NUGET_PACKAGES) { $env:NUGET_PACKAGES } else {
    $line = dotnet nuget locals global-packages --list --force-english-output
    if ($line -notmatch '^global-packages:[ ]+(.+)$') { throw 'Could not locate the NuGet global packages folder.' }
    $Matches[1].Trim()
}
$sdk = Join-Path $cache 'microsoft.web.webview2/1.0.3719.77'
$core = Join-Path $sdk 'lib_manual/netcoreapp3.0/Microsoft.Web.WebView2.Core.dll'
$loader = Join-Path $sdk "runtimes/$rid/native/WebView2Loader.dll"
if (!(Test-Path -LiteralPath $core -PathType Leaf) -or !(Test-Path -LiteralPath $loader -PathType Leaf)) {
    throw "The pre-resolved WebView2 1.0.3719.77 SDK with the $rid loader is required."
}
$probe = Join-Path $root "artifacts/webview-downloads-$([Guid]::NewGuid().ToString('N'))"
New-Item -ItemType Directory -Path "$probe/frontend" | Out-Null
$project = Join-Path $probe 'DownloadProbe.csproj'
Set-Content -LiteralPath $project @'
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup><TargetFramework>net11.0</TargetFramework><OutputType>Exe</OutputType><AllowUnsafeBlocks>true</AllowUnsafeBlocks></PropertyGroup>
  <ItemGroup>
    <Compile Include="../../samples/SmokeTest.cs" Link="SmokeTest.cs" />
    <ProjectReference Include="../../src/Sharpite/Sharpite.csproj" />
    <Reference Include="Microsoft.Web.WebView2.Core" HintPath="$(ProbeWebView2Core)" Private="true" />
    <None Include="$(ProbeWebView2Loader)" Link="WebView2Loader.dll" CopyToOutputDirectory="Always" CopyToPublishDirectory="Always" />
  </ItemGroup>
  <Import Project="../../src/Sharpite.Build/Sharpite.targets" />
</Project>
'@
Set-Content "$probe/Program.cs" @'
using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Microsoft.Web.WebView2.Core;
using Sharpite;
using Sharpite.Samples;

[SupportedOSPlatform("windows")]
internal static partial class Program
{
    private const string AllowedFile = "ordinary.txt";
    private const string BlockedFile = "blocked.txt";
    private const string Marker = "sharpite-webview-download-probe";
    private static int attempted;

    [STAThread]
    private static void Main(string[] args)
    {
        bool hosted = Environment.GetEnvironmentVariable("GITHUB_ACTIONS") == "true" &&
            Environment.GetEnvironmentVariable("RUNNER_ENVIRONMENT") == "github-hosted";
        bool local = args.Length == 4 && args[3] == "--local-profile";
        if ((!hosted && !local) || args.Length != (local ? 4 : 3) ||
            args[1] != RuntimeInformation.RuntimeIdentifier || args[2] is not ("prepare" or "run"))
            throw new InvalidOperationException("Run the download probe with matching architecture and a disposable profile.");
        var root = Path.GetFullPath(args[0]);
        var profile = Directory.CreateDirectory(Path.Combine(root, "browser-profile")).FullName;
        var downloads = Directory.CreateDirectory(Path.Combine(root, "downloads")).FullName;
        Environment.SetEnvironmentVariable("WEBVIEW2_USER_DATA_FOLDER", profile);
        Environment.SetEnvironmentVariable("WEBVIEW2_BROWSER_EXECUTABLE_FOLDER", null);
        Environment.SetEnvironmentVariable("WEBVIEW2_ADDITIONAL_BROWSER_ARGUMENTS", null);
        if (args[2] == "prepare")
        {
            PrepareDownloadProfile(profile, downloads);
            Console.WriteLine("PASS: setup browser saved the download directory and released the fixture profile");
        }
        else RunProbe(downloads);
    }

    private static void PrepareDownloadProfile(string profile, string downloads)
    {
        if (OleInitialize(0) < 0) throw new InvalidOperationException("Could not initialize the fixture UI apartment.");
        nint parent = 0;
        CoreWebView2Controller? controller = null;
        try
        {
            parent = CreateWindowEx(0, "STATIC", "", 0x00CF0000, 0, 0, 160, 120, 0, 0, 0, 0);
            if (parent == 0) throw new InvalidOperationException("Could not create the hidden WebView2 setup window.");
            var environment = Pump(CoreWebView2Environment.CreateAsync(userDataFolder: profile), "creating the setup environment");
            controller = Pump(environment.CreateCoreWebView2ControllerAsync(parent), "creating the setup controller");
            controller.IsVisible = false;
            var settings = controller.CoreWebView2.Profile;
            if (!SamePath(environment.UserDataFolder, profile) ||
                !Path.GetFullPath(settings.ProfilePath).StartsWith(profile + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("WebView2 selected a profile outside the probe directory.");
            settings.DefaultDownloadFolderPath = downloads;
            if (!SamePath(settings.DefaultDownloadFolderPath, downloads))
                throw new InvalidOperationException("WebView2 did not retain the fixture download directory.");
            // The profile preference is in place. Let WebView2 release the profile
            // before the Sharpite adapter opens it through its own environment.
            var exited = new TaskCompletionSource<CoreWebView2BrowserProcessExitKind>(TaskCreationOptions.RunContinuationsAsynchronously);
            environment.BrowserProcessExited += (_, eventArgs) => exited.TrySetResult(eventArgs.BrowserProcessExitKind);
            controller.Close();
            controller = null;
            if (Pump(exited.Task, "waiting for the setup browser to release its profile") != CoreWebView2BrowserProcessExitKind.Normal)
                throw new InvalidOperationException("The WebView2 setup browser did not exit normally.");
        }
        finally
        {
            controller?.Close();
            if (parent != 0) DestroyWindow(parent);
            OleUninitialize();
        }
    }

    private static void RunProbe(string downloads)
    {
        using var app = SharpiteApp.CreateBuilder()
            .Identity("org.sharpite.probe.downloads." + Guid.NewGuid().ToString("N"), "WebView2 download probe")
            .MainWindow(w => w.Profile("shared").Navigate("/?blocked").DisableBrowserDownloads())
            .Window("ordinary", w => w.Profile("shared").Navigate("/?ordinary"))
            .UseAssetMiddleware(next => (window, request, token) =>
            {
                var name = request.RequestUri?.AbsolutePath;
                bool blocked = window.Name == "main" && name == "/blocked.txt";
                bool ordinary = window.Name == "ordinary" && name == "/ordinary.txt";
                if (!blocked && !ordinary) return next(window, request, token);
                var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(Marker) };
                response.Content.Headers.ContentDisposition = new ContentDispositionHeaderValue("attachment")
                {
                    FileName = blocked ? BlockedFile : AllowedFile
                };
                response.Headers.CacheControl = new CacheControlHeaderValue { NoStore = true };
                Interlocked.Or(ref attempted, blocked ? 1 : 2);
                return ValueTask.FromResult(response);
            })
            .Build();
        Environment.ExitCode = 1;
        using var quit = new CancellationTokenSource();
        using var smoke = new SmokeTest(TimeProvider.System, 45, error =>
        {
            if (error is null)
            {
                Console.WriteLine("PASS: blocked WebView2 produced no download and its ordinary peer saved the expected bytes");
                Environment.ExitCode = 0;
            }
            else Console.Error.WriteLine(error);
            app.Quit();
        });
        app.Error += error => smoke.Fail($"{error.Source}: {error.Message}");
        smoke.Begin("both attachment requests and the ordinary download");
        var verify = VerifyDownloads(downloads, smoke, quit.Token);
        try { app.Run(); }
        finally
        {
            quit.Cancel();
            verify.GetAwaiter().GetResult();
        }
    }

    private static async Task VerifyDownloads(string downloads, SmokeTest smoke, CancellationToken token)
    {
        try
        {
            var allowedPath = Path.Combine(downloads, AllowedFile);
            long firstComplete = 0;
            while (true)
            {
                if (Directory.EnumerateFiles(downloads, "blocked*").Any())
                {
                    smoke.Fail("The blocked window created a download.");
                    return;
                }
                if (Volatile.Read(ref attempted) == 3 && DownloadMatches(allowedPath))
                {
                    if (firstComplete == 0) firstComplete = Stopwatch.GetTimestamp();
                    if (Stopwatch.GetElapsedTime(firstComplete) >= TimeSpan.FromSeconds(2))
                    {
                        smoke.Pass();
                        return;
                    }
                }
                await Task.Delay(100, token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception exception) { smoke.Fail(exception.Message); }
    }

    private static bool DownloadMatches(string path)
    {
        try { return File.ReadAllText(path) == Marker; }
        catch (IOException) { return false; }
    }

    private static bool SamePath(string first, string second) =>
        string.Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(first)),
            Path.TrimEndingDirectorySeparator(Path.GetFullPath(second)), StringComparison.OrdinalIgnoreCase);

    private static T Pump<T>(Task<T> task, string phase)
    {
        long start = Stopwatch.GetTimestamp();
        while (!task.IsCompleted && Stopwatch.GetElapsedTime(start) < TimeSpan.FromSeconds(25))
        {
            while (PeekMessage(out var message, 0, 0, 0, 1) != 0)
            {
                TranslateMessage(in message);
                DispatchMessage(in message);
            }
            Thread.Sleep(10);
        }
        return task.IsCompleted ? task.GetAwaiter().GetResult() : throw new TimeoutException($"Timed out {phase}.");
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Message
    {
        internal nint Window;
        internal uint Id;
        internal nuint WParam;
        internal nint LParam;
        internal uint Time;
        internal int X, Y;
        internal uint Private;
    }

    [LibraryImport("ole32.dll")] private static partial int OleInitialize(nint reserved);
    [LibraryImport("ole32.dll")] private static partial void OleUninitialize();
    [LibraryImport("user32.dll", EntryPoint = "CreateWindowExW", StringMarshalling = StringMarshalling.Utf16)]
    private static partial nint CreateWindowEx(uint exStyle, string className, string title, uint style, int x, int y,
        int width, int height, nint parent, nint menu, nint instance, nint parameter);
    [LibraryImport("user32.dll")] private static partial int DestroyWindow(nint window);
    [LibraryImport("user32.dll", EntryPoint = "PeekMessageW")]
    private static partial int PeekMessage(out Message message, nint window, uint min, uint max, uint remove);
    [LibraryImport("user32.dll")] private static partial int TranslateMessage(in Message message);
    [LibraryImport("user32.dll", EntryPoint = "DispatchMessageW")] private static partial nint DispatchMessage(in Message message);
}
'@
Set-Content "$probe/frontend/index.html" @'
<!doctype html><meta charset="utf-8"><title>WebView2 download probe</title>
<script type="module">
const name = location.search === '?blocked' ? 'blocked.txt' : 'ordinary.txt';
const link = document.createElement('a');
link.href = '/' + name;
link.download = name;
document.body.append(link);
link.click();
</script>
'@
$properties = @("-p:ProbeWebView2Core=$core", "-p:ProbeWebView2Loader=$loader", '-p:UseSharedCompilation=false', '-m:1', '-v:q')
if ($RuntimeIdentifier) {
    $output = "$probe/published"
    dotnet publish $project -c Release -r $rid --self-contained true -o $output @properties
} else {
    $output = "$probe/bin/Release/net11.0"
    dotnet build $project -c Release @properties
}
$exe = "$output/DownloadProbe.exe"
if ($BuildOnly) { $exe; return }
foreach ($phase in 'prepare', 'run') {
    $arguments = @($probe, $rid, $phase)
    if ($WithLocalProfile) { $arguments += '--local-profile' }
    Invoke-SharpiteSmoke $exe $arguments -TimeoutSeconds 75
}
