#Requires -Version 7.3
param(
    [ValidateSet('win-x64', 'win-x86', 'win-arm64')] [string] $RuntimeIdentifier = [Runtime.InteropServices.RuntimeInformation]::RuntimeIdentifier,
    [string] $NativeDirectory,
    [string] $ArtifactsPath,
    [switch] $BuildOnly,
    [switch] $WithLocalProfile
)

$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
if (!$IsWindows -or (!$BuildOnly -and !$WithLocalProfile -and
    ($env:GITHUB_ACTIONS -cne 'true' -or $env:RUNNER_ENVIRONMENT -cne 'github-hosted'))) {
    throw 'Run this modal-dialog fixture on a disposable hosted Windows runner or pass -WithLocalProfile to test only its own windows.'
}
. "$PSScriptRoot/smoke.ps1"
$root = (Resolve-Path -LiteralPath "$PSScriptRoot/..").Path
if (!$NativeDirectory) { $NativeDirectory = Join-Path $root "artifacts/native/$RuntimeIdentifier" }
$artifacts = if ($ArtifactsPath) { [IO.Path]::GetFullPath($ArtifactsPath) } else { Join-Path $root 'artifacts' }
$probe = Join-Path $artifacts "message-buttons-$([Guid]::NewGuid().ToString('N'))"
New-Item -ItemType Directory -Path $probe | Out-Null
$project = Join-Path $probe 'MessageButtonsProbe.csproj'
$reference = [Security.SecurityElement]::Escape((Join-Path $root 'src/Sharpite/Sharpite.csproj'))
$manifest = [Security.SecurityElement]::Escape((Join-Path $root 'src/Sharpite.Build/Sharpite.manifest'))
Set-Content -LiteralPath $project @"
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <TargetFramework>net11.0-windows</TargetFramework>
    <OutputType>Exe</OutputType>
    <UseWPF>true</UseWPF>
    <AllowUnsafeBlocks>true</AllowUnsafeBlocks>
    <ImplicitUsings>enable</ImplicitUsings>
    <ApplicationManifest>$manifest</ApplicationManifest>
  </PropertyGroup>
  <ItemGroup>
    <ProjectReference Include="$reference" />
    <EmbeddedResource Include="settings.txt" LogicalName="Sharpite.Settings" />
    <EmbeddedResource Include="frontend.zip" LogicalName="Sharpite.Assets" />
  </ItemGroup>
</Project>
"@
[IO.File]::WriteAllText((Join-Path $probe 'settings.txt'), "Embedded`nmessage-buttons-fixture`nfalse`nfalse`n")
Set-Content -LiteralPath "$probe/index.html" '<!doctype html><meta charset="utf-8"><title>Message button probe</title>'
Compress-Archive -LiteralPath "$probe/index.html" -DestinationPath "$probe/frontend.zip"
Set-Content -LiteralPath "$probe/Program.cs" @'
using System.Runtime.InteropServices;
using System.Windows.Automation;
using Sharpite;

if (RuntimeInformation.RuntimeIdentifier != args[0])
    throw new InvalidOperationException("The fixture architecture does not match.");
using var app = SharpiteApp.CreateBuilder()
    .Identity("org.sharpite.probe.messagebuttons." + Guid.NewGuid().ToString("N"), "Message button probe")
    .MainWindow(window => window.Title(Probe.OwnerTitle))
    .Build();
bool started = false;
app.Error += error => Fail(new InvalidOperationException(error.Message));
app.WindowReady += async window =>
{
    if (started) return;
    started = true;
    try
    {
        await Probe.Check(window, "stock-ok", new(), [1], 1, DialogMessageResult.Ok);
        await Probe.Check(window, "stock-ok-cancel", new() { Buttons = DialogMessageButtons.OkCancel }, [1, 2], 2, DialogMessageResult.Cancel);
        await Probe.Check(window, "stock-yes-no", new() { Buttons = DialogMessageButtons.YesNo }, [6, 7], 7, DialogMessageResult.No);
        await Probe.Check(window, "stock-dismiss", new() { Buttons = DialogMessageButtons.YesNo }, [6, 7], null, DialogMessageResult.Cancel);
        await Probe.Check(window, "stock-yes-no-cancel", new() { Buttons = DialogMessageButtons.YesNoCancel }, [6, 7, 2], 6, DialogMessageResult.Yes);
        var custom = new DialogMessageOptions
        {
            Buttons = DialogMessageButtons.YesNoCancel,
            Severity = DialogMessageKind.Warning,
            ButtonCaptions = new Dictionary<DialogMessageResult, string>
            {
                [DialogMessageResult.Yes] = "Enregistrer",
                [DialogMessageResult.No] = "Ignorer les changements",
                [DialogMessageResult.Cancel] = "Retour à l’éditeur",
            },
        };
        string[] labels = ["Enregistrer", "Ignorer les changements", "Retour à l’éditeur"];
        await Probe.Check(window, "custom-no", custom, [100, 101, 102], 101, DialogMessageResult.No, labels);
        await Probe.Check(window, "custom-cancel", custom, [100, 101, 102], 102, DialogMessageResult.Cancel, labels);
        await Probe.Check(window, "custom-dismiss", custom, [100, 101, 102], null, DialogMessageResult.Cancel, labels);
        Console.WriteLine($"PASS: {args[0]} owned Windows TaskDialog named sets, exact custom captions, selection and dismissal");
        app.Quit();
    }
    catch (Exception error) { Fail(error); }
};
app.Run();

void Fail(Exception error)
{
    Console.Error.WriteLine(error);
    app.Exit(1);
}

internal static partial class Probe
{
    internal static readonly string OwnerTitle = "Sharpite message probe " + Guid.NewGuid().ToString("N");
    private const string CommandButtonPrefix = "CommandButton_";
    private const uint OwnerRelationship = 4, Close = 0x0010, ClickTaskDialogButton = 0x0400 + 102;

    internal static async Task Check(Window window, string name, DialogMessageOptions options, int[] expectedIds, int? choose,
        DialogMessageResult expectedResult, string[]? captions = null)
    {
        string title = $"{OwnerTitle} {name}";
        var observer = Task.Run(() => Observe(title, expectedIds, choose, captions));
        var result = await window.ShowMessageAsync(title, "Fixture message", options);
        await observer;
        if (result != expectedResult) throw new InvalidOperationException($"{name} returned {result} instead of {expectedResult}.");
    }

    private static async Task Observe(string title, int[] expectedIds, int? choose, string[]? captions)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(6));
        while (true)
        {
            nint owner = FindWindowW("SharpiteWindow", OwnerTitle);
            nint dialog = FindWindowW("#32770", title);
            if (IsOwnDialog(dialog, owner) && IsWindowVisible(dialog) != 0)
            {
                bool selecting = false;
                try
                {
                    var controls = ReadVisibleButtons(dialog);
                    int[] visible = controls.Select(button => CommandButtonId(button.AutomationId)).Where(id => id > 0).ToArray();
                    if (!visible.Order().SequenceEqual(expectedIds.Order()))
                        throw new InvalidOperationException($"Unexpected visible buttons for {title}: " +
                            string.Join(", ", controls.Select(button => $"{button.AutomationId}={button.Name}")) + ".");
                    if (captions is not null)
                    {
                        for (int i = 0; i < captions.Length; i++)
                            if (controls.Single(button => CommandButtonId(button.AutomationId) == expectedIds[i]).Name != captions[i])
                                throw new InvalidOperationException($"Wrong custom caption on button {expectedIds[i]}.");
                    }
                    selecting = choose.HasValue;
                }
                finally
                {
                    if (!IsOwnDialog(dialog, owner) || PostMessageW(dialog, selecting ? ClickTaskDialogButton : Close,
                        selecting ? (nuint)choose.GetValueOrDefault() : 0, 0) == 0)
                        throw new InvalidOperationException("The probe could not dismiss its own dialog.");
                }
                while (IsOwnDialog(dialog, owner)) await Task.Delay(20, timeout.Token);
                return;
            }
            await Task.Delay(20, timeout.Token);
        }
    }

    private static bool IsOwnDialog(nint dialog, nint owner) => OwnWindow(dialog) && OwnWindow(owner) &&
        GetWindow(dialog, OwnerRelationship) == owner;

    private static bool OwnWindow(nint window) => window != 0 && GetWindowThreadProcessId(window, out uint pid) != 0 &&
        pid == (uint)Environment.ProcessId;

    private static int CommandButtonId(string automationId)
    {
        var id = automationId.StartsWith(CommandButtonPrefix, StringComparison.Ordinal)
            ? automationId.AsSpan(CommandButtonPrefix.Length)
            : automationId.AsSpan();
        return int.TryParse(id, out int value) ? value : 0;
    }

    private static AutomationElement.AutomationElementInformation[] ReadVisibleButtons(nint dialog)
    {
        // Modern TaskDialogs expose their buttons via DirectUI instead of child HWNDs.
        return AutomationElement.FromHandle(dialog)
            .FindAll(TreeScope.Descendants, new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Button))
            .Cast<AutomationElement>().Select(button => button.Current)
            .Where(button => button.ProcessId == Environment.ProcessId && !button.IsOffscreen).ToArray();
    }

    [LibraryImport("user32.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static partial nint FindWindowW(string className, string title);
    [LibraryImport("user32.dll")]
    private static partial nint GetWindow(nint window, uint relationship);
    [LibraryImport("user32.dll")]
    private static partial uint GetWindowThreadProcessId(nint window, out uint processId);
    [LibraryImport("user32.dll")]
    private static partial int IsWindowVisible(nint window);
    [LibraryImport("user32.dll")]
    private static partial int PostMessageW(nint window, uint message, nuint wParam, nint lParam);
}
'@

$output = Join-Path $probe 'published'
$env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'
$env:DOTNET_CLI_USE_MSBUILD_SERVER = '0'
dotnet publish $project -c Release -r $RuntimeIdentifier --self-contained true -o $output `
    --artifacts-path "$probe/build" -p:NuGetAudit=false -p:UseSharedCompilation=false --disable-build-servers -m:1 -v:q
$exe = Join-Path $output 'MessageButtonsProbe.exe'
if ($BuildOnly) { $exe; return }
Copy-Item -LiteralPath (Join-Path $NativeDirectory 'sharpite_native.dll') -Destination $output
$profile = Join-Path $probe 'profile'
New-Item -ItemType Directory -Path $profile | Out-Null
Invoke-SharpiteSmoke $exe @($RuntimeIdentifier) -TimeoutSeconds 90 -Environment @{ WEBVIEW2_USER_DATA_FOLDER = $profile }
