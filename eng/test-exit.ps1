#Requires -Version 7.3
param([switch] $Chromium, [switch] $PublishAot, [ValidateSet('win-x86')] [string] $RuntimeIdentifier)

$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
if ($RuntimeIdentifier -and (!$IsWindows -or $Chromium -or $PublishAot)) {
    throw 'The win-x86 fixture requires Windows WebView2 and managed publishing.'
}
$root = Split-Path $PSScriptRoot -Parent
$probe = Join-Path $root ('artifacts/exit-' + [Guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path "$probe/frontend" | Out-Null
$project = "$probe/ExitProbe.csproj"
Copy-Item "$root/samples/Sharpite.Demo/Sharpite.Demo.csproj" $project
Set-Content "$probe/Program.cs" @'
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Sharpite;
using System.Runtime.InteropServices;

if (Environment.GetEnvironmentVariable("SHARPITE_EXPECT_X86") == "1" &&
    RuntimeInformation.ProcessArchitecture != Architecture.X86)
    throw new PlatformNotSupportedException("The exit fixture must run in an x86 process.");

Check.Mode = args[0];
Check.Status = args[1];
Environment.ExitCode = 19;
var builder = SharpiteApp.CreateBuilder(args).Identity("org.sharpite.exit-probe", "Exit probe")
    .MainWindow(window => window.AllowDesktop(Check.Mode == "legacy" ? DesktopAccess.AppLifecycle : DesktopAccess.AppExit));
builder.Services.AddHostedService<ShutdownProbe>();
if (args.Contains("--chromium")) builder.UseBackend(WebViewBackend.Chromium);
using (var app = builder.Build())
{
    Check.App = app;
    app.Run();
}
File.WriteAllText(Path.Combine(Check.Status, "returned"), Environment.ExitCode.ToString());

sealed class ShutdownProbe : IHostedService, IDisposable
{
    public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    public async Task StopAsync(CancellationToken cancellationToken)
    {
        await Task.Delay(25, cancellationToken);
        File.WriteAllText(Path.Combine(Check.Status, "stopped"), "stopped");
    }

    public void Dispose()
    {
        if (File.Exists(Path.Combine(Check.Status, "stopped")))
            File.WriteAllText(Path.Combine(Check.Status, "disposed"), "disposed");
    }
}

/// <summary>Exposes the shutdown checks for the test frontend.</summary>
public static class Check
{
    internal static SharpiteApp App = null!;
    internal static string Mode = "", Status = "";

    /// <summary>Gets the test case.</summary>
    [JsFunction] public static string GetMode() => Mode;

    /// <summary>Records the transport checks before initiating shutdown.</summary>
    [JsFunction] public static void Verified() => File.WriteAllText(Path.Combine(Status, "verified"), "verified");

    /// <summary>Submits competing exit requests from managed code.</summary>
    [JsFunction] public static void ExitFromCode()
    {
        App.Exit(-2);
        App.Exit(79);
    }

    /// <summary>Records an unexpected frontend failure.</summary>
    [JsFunction] public static void Failed(string message)
    {
        File.WriteAllText(Path.Combine(Status, "error"), message);
        App.Quit();
    }
}
'@
Set-Content "$probe/frontend/index.html" @'
<!doctype html><title>Sharpite exit probe</title>
<script type="module">
import { desktop, exitFromCode, failed, getMode, verified } from './sharpite/bindings.js';
const app = desktop.app;
async function rejected(call, expected) {
    try { await call(); }
    catch (error) { if (!expected || error.message === expected) return; throw error; }
    throw new Error('The exit probe expected a rejected call.');
}
try {
    const mode = await getMode();
    if (mode === 'legacy') {
        await rejected(() => app.exit(103), 'forbidden');
    } else {
        await rejected(() => app.quit(), 'forbidden');
        await rejected(() => app.restart(), 'forbidden');
        for (const value of [42.5, 2 ** 31, null, '42'])
            await rejected(() => app.exit(value));
        await rejected(() => app.exit(42, 43));
    }
    await verified();
    if (mode === 'legacy') await app.quit();
    else if (mode === 'managed') await exitFromCode();
    else if (mode === 'default') await app.exit(undefined);
    else await app.exit(42);
} catch (error) { await failed(String(error)); }
</script>
'@

$backend = @(if ($Chromium) { '-p:SharpiteBundleChromium=true' })
$suffix = if ($IsWindows) { '.exe' } else { '' }
if ($RuntimeIdentifier) {
    $output = "$probe/published"
    dotnet publish $project -c Release -r $RuntimeIdentifier --self-contained true -o $output -p:UseSharedCompilation=false -m:1 -v:q
    $launches = @(@{ File = "$output/ExitProbe.exe"; Label = "$RuntimeIdentifier apphost"; Args = @() })
} elseif ($PublishAot) {
    $publish = @('-c', 'Release', '-p:PublishAot=true', '-p:JsonSerializerIsReflectionEnabledByDefault=false',
        '-p:UseSharedCompilation=false', '-m:1', '-v:q', '-o', "$probe/published")
    dotnet publish $project @publish @backend
    $launches = @(@{ File = "$probe/published/ExitProbe$suffix"; Label = 'Native AOT'; Args = @() })
} else {
    dotnet build $project -p:UseSharedCompilation=false -m:1 -v:q @backend
    $bin = "$probe/bin/Debug/net11.0"
    $launches = @(
        @{ File = "$bin/ExitProbe$suffix"; Label = 'apphost'; Args = @() },
        @{ File = 'dotnet'; Label = 'dotnet'; Args = @("$bin/ExitProbe.dll") },
        @{ File = 'dotnet'; Label = 'dev'; Args = @("$root/src/Sharpite.Cli/bin/Debug/net11.0/Sharpite.Cli.dll", 'dev', '--project', $project, '--no-build', '--') }
    )
}
$cases = @{ bridge = 42; managed = -2; default = 0; legacy = 19 }
foreach ($launch in $launches) {
    foreach ($case in $cases.GetEnumerator()) {
        $status = Join-Path $probe "$($launch.Label)-$($case.Key)"
        New-Item -ItemType Directory -Path $status | Out-Null
        $start = [Diagnostics.ProcessStartInfo]::new($launch.File)
        $start.WorkingDirectory = $probe
        $start.UseShellExecute = $false
        foreach ($arg in (@($launch.Args) + @($case.Key, $status))) { $start.ArgumentList.Add($arg) }
        if ($Chromium) { $start.ArgumentList.Add('--chromium') }
        if ($RuntimeIdentifier) { $start.Environment['SHARPITE_EXPECT_X86'] = '1' }
        $expected = if ($IsWindows) { $case.Value } else { $case.Value -band 255 }
        $child = [Diagnostics.Process]::Start($start)
        try {
            if (!$child.WaitForExit(45000)) {
                $child.Kill($true)
                throw "The $($launch.Label) exit probe timed out in $status."
            }
            if (Test-Path "$status/error") { throw (Get-Content "$status/error" -Raw) }
            foreach ($marker in 'verified', 'stopped', 'disposed', 'returned') {
                if (!(Test-Path "$status/$marker")) { throw "The exit probe did not record $marker in $status." }
            }
            if ($child.ExitCode -ne $expected -or (Get-Content "$status/returned") -ne "$($case.Value)") {
                throw "The exit probe expected status $expected, received $($child.ExitCode) in $status."
            }
            Write-Host "PASS: $($launch.Label) $($case.Key) exited with $expected after hosted shutdown and disposal"
        } finally { $child.Dispose() }
    }
}
