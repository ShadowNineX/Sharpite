#Requires -Version 7.3
param(
    [ValidateSet('win-x64', 'win-x86', 'win-arm64')] [string] $RuntimeIdentifier = [Runtime.InteropServices.RuntimeInformation]::RuntimeIdentifier,
    [string] $NativeDirectory,
    [string] $ArtifactsPath,
    [switch] $BuildOnly
)

$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
if (!$IsWindows) { throw 'This WebView2 probe requires Windows.' }
. "$PSScriptRoot/smoke.ps1"
$root = (Resolve-Path -LiteralPath "$PSScriptRoot/..").Path
if (!$NativeDirectory) { $NativeDirectory = Join-Path $root "artifacts/native/$RuntimeIdentifier" }
$artifacts = if ($ArtifactsPath) { [IO.Path]::GetFullPath($ArtifactsPath) } else { Join-Path $root 'artifacts' }
$probe = Join-Path $artifacts "webview2-non-client-$([Guid]::NewGuid().ToString('N'))"
New-Item -ItemType Directory -Path $probe | Out-Null
$project = Join-Path $probe 'NonClientProbe.csproj'
$reference = [Security.SecurityElement]::Escape((Join-Path $root 'src/Sharpite/Sharpite.csproj'))
Set-Content -LiteralPath $project @"
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <TargetFramework>net11.0</TargetFramework>
    <OutputType>Exe</OutputType>
    <AllowUnsafeBlocks>true</AllowUnsafeBlocks>
    <ImplicitUsings>enable</ImplicitUsings>
  </PropertyGroup>
  <ItemGroup>
    <ProjectReference Include="$reference" />
    <EmbeddedResource Include="settings.txt" LogicalName="Sharpite.Settings" />
    <EmbeddedResource Include="frontend.zip" LogicalName="Sharpite.Assets" />
  </ItemGroup>
</Project>
"@
[IO.File]::WriteAllText((Join-Path $probe 'settings.txt'), "Embedded`nnon-client-fixture`nfalse`nfalse`n")
Set-Content -LiteralPath "$probe/index.html" '<!doctype html><meta charset="utf-8"><title>WebView2 settings probe</title>'
Compress-Archive -LiteralPath "$probe/index.html" -DestinationPath "$probe/frontend.zip"
Set-Content -LiteralPath "$probe/Program.cs" @'
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using Sharpite;

if (RuntimeInformation.RuntimeIdentifier != args[0])
    throw new InvalidOperationException("The fixture architecture does not match.");

using var app = SharpiteApp.CreateBuilder()
    .Identity("org.sharpite.probe.nonclient." + Guid.NewGuid().ToString("N"), "WebView2 settings probe")
    .RegisterResourceScheme("fixture", (_, _, _) => ValueTask.FromResult(new HttpResponseMessage
    {
        Content = new StringContent("<!doctype html><title>Local resource probe</title>", Encoding.UTF8, "text/html"),
    }))
    .MainWindow(w => w.Borderless().UseWebView2NonClientRegions().DisablePageJavaScript())
    .Window("off", w => w.Borderless().UseWebView2NonClientRegions().UseWebView2NonClientRegions(false))
    .Window("automatic", w => w.Borderless().UseWebView2NonClientRegions(false).UseWebView2NonClientRegions(null))
    .Window("decorated", _ => { })
    .Window("resource", w => w.NavigateResource("fixture").UseWebView2NonClientRegions())
    .Build();
var expected = new Dictionary<string, int>(StringComparer.Ordinal)
{
    ["main"] = 1, ["off"] = 0, ["automatic"] = 1, ["decorated"] = 0, ["resource"] = 1,
};
var seen = new HashSet<string>(StringComparer.Ordinal);
var navigations = 0;
app.Error += error => Fail(new InvalidOperationException(error.Message));
app.WindowReady += window =>
{
    try
    {
        var actual = Probe.ReadSetting(Probe.WindowId(window));
        if (actual != expected[window.Name])
            throw new InvalidOperationException($"Expected Settings9 value {expected[window.Name]} for {window.Name}, got {actual}.");
        window.Hide();
        if (window.Name == "main" && ++navigations == 1)
        {
            try
            {
                window.Navigate("https://127.0.0.1:1/");
                throw new InvalidOperationException("A local window accepted an external navigation target.");
            }
            catch (ArgumentException) { }
            ExpectWindowRejection("remote", w => w.Navigate("https://127.0.0.1:1/").UseWebView2NonClientRegions());
            ExpectWindowRejection("embedded", w => w.EmbedInNativeWindow((nint)1, 0, 0, 20, 20).UseWebView2NonClientRegions());
            window.Navigate("/?second");
            return;
        }
        seen.Add(window.Name);
        if (seen.Count != expected.Count) return;
        Console.WriteLine($"PASS: {args[0]} WebView2 Settings9 explicit on/off, automatic, default, trusted resource, same-origin reload and remote/child rejection");
        app.Quit();
    }
    catch (Exception error) { Fail(error); }
};
app.Run();

void ExpectWindowRejection(string name, Action<WindowOptions> configure)
{
    try { app.OpenWindow(name, configure); }
    catch (InvalidOperationException error) when (error.Message.Contains("trusted local top-level window", StringComparison.Ordinal))
    {
        if (app.TryGetWindow(name, out _)) throw new InvalidOperationException("A rejected window was left open.");
        return;
    }
    throw new InvalidOperationException($"The {name} webview accepted explicit native CSS drag regions.");
}

void Fail(Exception error)
{
    Console.Error.WriteLine(error);
    app.Exit(1);
}

internal static partial class Probe
{
    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "get_Id")]
    internal static extern int WindowId(Window window);

    [LibraryImport("sharpite_native", EntryPoint = "sp_webview_non_client_regions")]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    internal static partial int ReadSetting(int id);
}
'@

$output = Join-Path $probe 'published'
$env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'
$env:DOTNET_CLI_USE_MSBUILD_SERVER = '0'
dotnet publish $project -c Release -r $RuntimeIdentifier --self-contained true -o $output `
    --artifacts-path "$probe/build" -p:NuGetAudit=false -p:UseSharedCompilation=false --disable-build-servers -m:1 -v:q
$exe = Join-Path $output 'NonClientProbe.exe'
if ($BuildOnly) { $exe; return }
Copy-Item -LiteralPath (Join-Path $NativeDirectory 'sharpite_native.dll') -Destination $output
$profile = Join-Path $probe 'profile'
New-Item -ItemType Directory -Path $profile | Out-Null
Invoke-SharpiteSmoke $exe @($RuntimeIdentifier) -TimeoutSeconds 75 -Environment @{ WEBVIEW2_USER_DATA_FOLDER = $profile }
