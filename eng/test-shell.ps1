#Requires -Version 7.3
param([switch] $Chromium, [switch] $PublishAot, [switch] $BuildOnly,
    [string] $RuntimeIdentifier = [Runtime.InteropServices.RuntimeInformation]::RuntimeIdentifier)

$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
. "$PSScriptRoot/smoke.ps1"
$root = Split-Path $PSScriptRoot -Parent
$probe = Join-Path $root ('artifacts/shell-' + [Guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path "$probe/frontend", "$probe/obj/worker" | Out-Null
$worker = "$probe/obj/worker/Worker.csproj"
Set-Content $worker @'
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <OutputType>Exe</OutputType>
  </PropertyGroup>
</Project>
'@
Set-Content "$probe/obj/worker/Program.cs" @'
using System.Text;
using System.Text.Json;

Console.OutputEncoding = new UTF8Encoding(false);
switch (args[0])
{
    case "inspect":
        Console.Write(JsonSerializer.Serialize(new
        {
            Arguments = args[1..],
            CorrectDirectory = Path.GetFileName(Environment.CurrentDirectory) == "worker kit",
            DirectoryName = Path.GetFileName(Environment.CurrentDirectory),
            Configured = Environment.GetEnvironmentVariable("SHARPITE_SHELL_FIXED") == "passed",
            ProfileValue = Environment.GetEnvironmentVariable("SHARPITE_SHELL_FIXED"),
            ParentVariableAbsent = Environment.GetEnvironmentVariable("SHARPITE_SHELL_PARENT") is null
        }));
        Console.Error.Write("fixture stderr");
        return 7;
    case "interactive":
        Console.Error.Write("ready");
        await Console.OpenStandardInput().CopyToAsync(Console.OpenStandardOutput());
        return 23;
    case "hang":
        Console.Error.Write("ready");
        await Task.Delay(Timeout.InfiniteTimeSpan);
        return 0;
    case "overflow":
        var buffer = new byte[64 * 1024];
        using (var output = Console.OpenStandardOutput())
            for (var index = 0; index < 80; ++index) await output.WriteAsync(buffer);
        return 0;
    default: return 1;
}
'@
dotnet publish $worker -c Release -r $RuntimeIdentifier --self-contained true -m:1 -v:q -o "$probe/sidecars/worker kit"

$project = "$probe/ShellProbe.csproj"
Set-Content $project @'
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <OutputType>Exe</OutputType>
    <SharpiteSidecarDirectory>sidecars</SharpiteSidecarDirectory>
  </PropertyGroup>
  <ItemGroup>
    <Compile Include="../../samples/SmokeTest.cs" Link="SmokeTest.cs" />
    <ProjectReference Include="../../src/Sharpite/Sharpite.csproj" />
  </ItemGroup>
  <Import Project="../../src/Sharpite.Build/Sharpite.targets" />
</Project>
'@
Set-Content "$probe/Program.cs" @'
using System.Diagnostics;
using Sharpite;
using Sharpite.Samples;

var suffix = OperatingSystem.IsWindows() ? ".exe" : "";
var worker = "sidecars/worker kit/Worker" + suffix;
Environment.SetEnvironmentVariable("SHARPITE_SHELL_PARENT", "fixture only");
var builder = SharpiteApp.CreateBuilder(args).CaptureFrontendErrors()
    .RegisterCommand("inspect", worker, options =>
    {
        options.FixedArguments = ["inspect"];
        options.ValidateArguments = arguments => arguments is ["report #1.txt", "", "two \"words\""];
        options.Environment.Add("SHARPITE_SHELL_FIXED", "passed");
        options.AddProfile("alternate", profile =>
        {
            profile.WorkingDirectory = "sidecars";
            profile.Environment.Add("SHARPITE_SHELL_FIXED", "profiled");
        });
    })
    .RegisterCommand("interactive", worker, options => options.FixedArguments = ["interactive"])
    .RegisterCommand("hold", worker, options => options.FixedArguments = ["hang"])
    .RegisterCommand("restricted", worker, options => options.FixedArguments = ["hang"])
    .RegisterCommand("overflow", worker, options => options.FixedArguments = ["overflow"])
    .RegisterCommand("private", Path.Combine(AppContext.BaseDirectory, worker), options => options.FixedArguments = ["hang"])
    .MainWindow(window => window.AllowCommand("inspect", ShellAccess.Execute)
        .AllowCommandProfile("inspect", "alternate")
        .AllowCommand("interactive", ShellAccess.Spawn | ShellAccess.Write)
        .AllowCommand("hold", ShellAccess.Spawn | ShellAccess.Kill)
        .AllowCommand("restricted", ShellAccess.Spawn)
        .AllowCommand("overflow", ShellAccess.Execute))
    .Window("unprofiled", window => window.Navigate("/unprofiled.html").AllowCommand("inspect", ShellAccess.Execute));
if (args.Contains("--chromium")) builder.UseBackend(WebViewBackend.Chromium);

using var app = builder.Build();
Environment.ExitCode = 1;
using var smoke = new SmokeTest(TimeProvider.System, 90, failure =>
{
    if (failure is null)
    {
        Environment.ExitCode = 0;
        Console.WriteLine("PASS: named sidecar grants, exact arguments, binary pipes, cancellation and document retirement");
    }
    else Console.Error.WriteLine(failure);
    app.Quit();
});
Check.Smoke = smoke;
app.Error += error => smoke.Fail($"{error.Source}: {error.Message}");
app.WindowReady += _ => smoke.Begin("the first child process check");
app.Run();

/// <summary>Exposes process checks to this test fixture.</summary>
public static class Check
{
    internal static SmokeTest Smoke = null!;
    private static volatile int finalChild;
    private static int completed;

    /// <summary>Records the helper the first page leaves running.</summary>
    [JsFunction] public static void LeaveRunning(int pid) => finalChild = pid;

    /// <summary>Returns the helper the first page left running.</summary>
    [JsFunction] public static int FinalChild() => finalChild;

    /// <summary>Records the next phase without extending the smoke deadline.</summary>
    [JsFunction] public static void Checkpoint(string phase)
    {
        Smoke.WaitingFor(phase);
        Console.WriteLine($"Shell probe: {phase}");
    }

    /// <summary>Waits for the local fixture process to exit.</summary>
    [JsFunction] public static async Task<bool> IsGone(int pid, CancellationToken token)
    {
        if (pid <= 0) return false;
        try
        {
            using var child = Process.GetProcessById(pid);
            await child.WaitForExitAsync(token).WaitAsync(TimeSpan.FromSeconds(5), token);
            return true;
        }
        catch (ArgumentException) { return true; }
        catch (TimeoutException) { return false; }
    }

    /// <summary>Completes the native smoke test.</summary>
    [JsFunction] public static void Finish(string? error)
    {
        if (error is not null) Smoke.Fail(error);
        else if (Interlocked.Increment(ref completed) == 2) Smoke.Pass();
    }
}
'@
Set-Content "$probe/frontend/index.html" @'
<!doctype html><title>Sharpite shell probe</title>
<script type="module">
import { checkpoint, desktop, finish, isGone, leaveRunning } from './sharpite/bindings.js';
const shell = desktop.shell;
const decode = new TextDecoder();
function check(test, message) { if (!test) throw new Error(message); }
async function rejected(call, expected) {
    try { await call(); } catch (error) { if (error.message === expected) return; throw error; }
    throw new Error('Expected ' + expected);
}
async function ready(command) {
    const first = (await command.events.next()).value;
    check(first?.type === 'stderr' && decode.decode(first.data) === 'ready', 'Missing sidecar readiness.');
}
try {
    const args = ['report #1.txt', '', 'two "words"'];
    await checkpoint('capture, launch profiles, and denied commands');
    const result = await shell.execute('inspect', { args });
    const stderr = decode.decode(result.stderr);
    check(result.code === 7 && stderr === 'fixture stderr', 'Unexpected helper status ' + result.code + ': ' + stderr);
    const details = JSON.parse(decode.decode(result.stdout));
    check(JSON.stringify(details.Arguments) === JSON.stringify(args), 'The argument vector changed.');
    check(details.Configured && details.CorrectDirectory && details.ParentVariableAbsent, 'The launch environment escaped its scope.');
    const profiled = await shell.execute('inspect', { args, profile: 'alternate' });
    const selected = JSON.parse(decode.decode(profiled.stdout));
    check(profiled.code === 7 && selected.DirectoryName === 'sidecars' && selected.ProfileValue === 'profiled' &&
        selected.ParentVariableAbsent && JSON.stringify(selected.Arguments) === JSON.stringify(args), 'The host profile was not applied.');
    await rejected(() => shell.execute('inspect', { args, profile: 'unknown' }), 'forbidden');
    await rejected(() => shell.execute('inspect', { args: ['disallowed'] }), 'forbidden');
    await rejected(() => shell.spawn('inspect', { args }), 'forbidden');
    await rejected(() => shell.execute('interactive'), 'forbidden');
    await rejected(() => shell.spawn('private'), 'forbidden');
    await rejected(() => shell.spawn('missing'), 'forbidden');
    await checkpoint('the captured output limit');
    await rejected(() => shell.execute('overflow'), 'binary_limit');

    await checkpoint('interactive process readiness');
    const interactive = await shell.spawn('interactive');
    await ready(interactive);
    await checkpoint('interactive writes, EOF, and exit');
    const view = new Uint8Array([0, 0, 1, 255, 0]).subarray(1, 4);
    await Promise.all([interactive.write(view), interactive.write('tail')]);
    await interactive.closeInput();
    const captured = [];
    let status;
    for await (const event of interactive.events) {
        if (event.type === 'stdout') captured.push(...event.data);
        if (event.type === 'exit') status = event.code;
    }
    check(captured.join(',') === '0,1,255,116,97,105,108' && status === 23, 'Input bytes or EOF changed.');

    await checkpoint('restricted process permissions and stream abort');
    const restricted = await shell.spawn('restricted');
    await ready(restricted);
    await rejected(() => restricted.write('bad'), 'forbidden');
    await rejected(() => restricted.closeInput(), 'forbidden');
    await rejected(() => restricted.kill(), 'forbidden');
    restricted.abort();
    check(await isGone(restricted.pid), 'Aborting the stream left its helper running.');

    await checkpoint('explicit process termination');
    const killed = await shell.spawn('hold');
    await ready(killed);
    await killed.kill();
    const ended = (await killed.events.next()).value;
    check(ended?.type === 'exit' && ended.code !== 0 && await isGone(killed.pid), 'Kill left its helper running.');

    await checkpoint('AbortSignal cancellation');
    const signal = new AbortController();
    const abortable = await shell.spawn('hold', { signal: signal.signal });
    await ready(abortable);
    signal.abort();
    check(await isGone(abortable.pid), 'AbortSignal left its helper running.');

    // The replacement document checks retirement while the desktop host is still running.
    const abandoned = await shell.spawn('hold');
    await ready(abandoned);
    await leaveRunning(abandoned.pid);
    await checkpoint('navigation to the cleanup check');
    location.href = '/verify.html';
} catch (error) { await finish(String(error)); }
</script>
'@
Set-Content "$probe/frontend/unprofiled.html" @'
<!doctype html><title>Scoped shell profile probe</title>
<script type="module">
import { desktop, finish } from './sharpite/bindings.js';
try {
    const args = ['report #1.txt', '', 'two "words"'];
    const denied = await desktop.shell.execute('inspect', { args, profile: 'alternate' }).then(() => false, e => e.message === 'forbidden');
    await finish(denied ? null : 'Another window used an ungranted profile.');
} catch (error) { await finish(String(error)); }
</script>
'@
Set-Content "$probe/frontend/verify.html" @'
<!doctype html><title>Sharpite shell probe</title>
<script type="module">
import { checkpoint, finalChild, finish, isGone } from './sharpite/bindings.js';
try {
    await checkpoint('process cleanup after navigation');
    await finish(await isGone(await finalChild()) ? null : 'Navigation left a helper running.');
}
catch (error) { await finish(String(error)); }
</script>
'@

$backend = @(if ($Chromium) { '-p:SharpiteBundleChromium=true' })
if ($PublishAot) { $backend += '-p:PublishAot=true', '-p:JsonSerializerIsReflectionEnabledByDefault=false' }
$publish = "$probe/published"
dotnet publish $project -c Release -r $RuntimeIdentifier --self-contained true -p:UseSharedCompilation=false -m:1 -v:q -o $publish @backend
$sidecars = "$probe/sidecars"
foreach ($file in Get-ChildItem -LiteralPath $sidecars -Recurse -File) {
    $relative = [IO.Path]::GetRelativePath($sidecars, $file.FullName)
    $copy = Get-Item -LiteralPath (Join-Path "$publish/sidecars" $relative)
    if ($copy.Length -ne $file.Length) { throw "The published sidecar file differs: $relative" }
}
if ($BuildOnly) { $publish; return }
$suffix = if ($IsWindows) { '.exe' } else { '' }
$options = @(if ($Chromium) { '--chromium' })
Invoke-SharpiteSmoke "$publish/ShellProbe$suffix" $options -TimeoutSeconds 125
