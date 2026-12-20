#Requires -Version 7.3
param([switch] $SkipInput, [switch] $Chromium)

$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
if (!$IsWindows) { throw 'This global shortcut probe requires Windows.' }

. "$PSScriptRoot/smoke.ps1"
$root = Split-Path $PSScriptRoot -Parent
$key = [Guid]::NewGuid().ToString('N')
$probe = Join-Path $root "artifacts/global-shortcuts-$key"
New-Item -ItemType Directory -Path "$probe/frontend" | Out-Null
Set-Content -LiteralPath "$probe/ShortcutProbe.csproj" @'
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <OutputType>Exe</OutputType>
  </PropertyGroup>
  <ItemGroup>
    <Compile Include="../../samples/SmokeTest.cs" Link="SmokeTest.cs" />
    <ProjectReference Include="../../src/Sharpite/Sharpite.csproj" />
  </ItemGroup>
  <Import Project="../../src/Sharpite.Build/Sharpite.targets" />
</Project>
'@
Set-Content -LiteralPath "$probe/Program.cs" @'
using System.Runtime.InteropServices;
using System.Text;
using Sharpite;
using Sharpite.Samples;

internal static class Program
{
    [STAThread]
    internal static void Main(string[] args)
    {
        if (args[0] == "--verify-free")
        {
            foreach (var key in File.ReadAllLines(args[1]).Select(ushort.Parse))
                ShortcutProbe.VerifyFree(key);
            Console.WriteLine("PASS: Win32 released all test accelerators after application shutdown.");
            return;
        }

        var keyId = Guid.ParseExact(args[0], "N").ToString("N");
        ShortcutProbe.MainTitle = $"Sharpite Shortcut Probe {keyId}";
        ShortcutProbe.CheckInput = !args.Contains("--skip-input");
        ShortcutProbe.ReserveKeys();
        File.WriteAllLines(args[1], [ShortcutProbe.PageKey.ToString(), ShortcutProbe.StartupKey.ToString(), ShortcutProbe.BatchKey.ToString()]);

        bool chromium = args.Contains("--chromium");
        var builder = SharpiteApp.CreateBuilder(args).Identity("org.sharpite.probe.shortcuts." + keyId, "Shortcut probe")
            .UseBackend(chromium ? WebViewBackend.Chromium : WebViewBackend.System)
            .CaptureFrontendErrors()
            .GlobalShortcut(ShortcutProbe.Accelerator(ShortcutProbe.StartupKey), ShortcutProbe.StartupPressed, ShortcutProbe.StartupReleased)
            .MainWindow(w => w.Title(ShortcutProbe.MainTitle).Size(530, 320)
                .AllowDesktop(DesktopAccess.Window | DesktopAccess.Shortcuts))
            .Window("peer", w => w.Title("Shortcut probe peer").Size(420, 280)
                .AllowDesktop(DesktopAccess.Window | DesktopAccess.Shortcuts))
            .Window("denied", w => w.Title("Shortcut probe denied").Size(420, 280)
                .AllowDesktop(DesktopAccess.Window));
        using var app = builder.Build();
        Environment.ExitCode = 1;
        using var smoke = new SmokeTest(TimeProvider.System, 24, error =>
        {
            if (error is null)
            {
                Environment.ExitCode = 0;
                Console.WriteLine($"PASS: global shortcuts through Windows {(chromium ? "Chromium" : "WebView2")}.");
            }
            else Console.Error.WriteLine(error);
            app.Quit();
        });
        ShortcutProbe.App = app;
        ShortcutProbe.Smoke = smoke;
        app.WindowReady += window => { if (window.Name == "main") smoke.Begin("shortcut lifecycle"); };
        app.Run();
    }
}

/// <summary>Isolated probe controls for the local test document.</summary>
public static class ShortcutProbe
{
    private const int PageBlocker = 0xB889;
    private const int StartupBlocker = 0xB88A;
    private const uint Modifiers = 0x4007; // Control | Alt | Shift | NoRepeat
    private static readonly TaskCompletionSource Registered = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private static readonly TaskCompletionSource Peer = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private static readonly TaskCompletionSource Denied = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private static int startupPresses;
    private static int managedPresses;
    private static int startupReleases;
    private static int managedReleases;
    internal static string MainTitle = "";
    internal static ushort PageKey;
    internal static ushort StartupKey;
    internal static ushort BatchKey;
    internal static bool CheckInput;
    internal static SharpiteApp App = null!;
    internal static SmokeTest Smoke = null!;

    internal static string Accelerator(ushort key) => $"Ctrl+Alt+Shift+F{key - 0x6F}";
    internal static void StartupPressed() => Interlocked.Increment(ref startupPresses);
    internal static void StartupReleased() => Interlocked.Increment(ref startupReleases);

    internal static void ReserveKeys()
    {
        PageKey = Reserve(PageBlocker);
        StartupKey = Reserve(StartupBlocker, PageKey);
        ReleaseStartupBlocker();
        BatchKey = Reserve(StartupBlocker, PageKey, StartupKey);
        ReleaseStartupBlocker();
    }

    private static ushort Reserve(int id, params ushort[] excluded)
    {
        foreach (var number in new[] { 18, 19, 20, 21, 22, 23, 24, 13, 14, 15, 16, 17 })
        {
            var key = (ushort)(0x6F + number);
            if (excluded.Contains(key)) continue;
            if (RegisterHotKey(0, id, Modifiers, key)) return key;
        }
        throw new InvalidOperationException("No available rare shortcut for the isolated probe.");
    }

    private static void ReleaseStartupBlocker()
    {
        if (!UnregisterHotKey(0, StartupBlocker)) throw new InvalidOperationException("Startup blocker could not be released.");
    }

    internal static void VerifyFree(ushort key)
    {
        if (!RegisterHotKey(0, StartupBlocker, Modifiers, key)) throw new InvalidOperationException($"{Accelerator(key)} is still occupied.");
        if (!UnregisterHotKey(0, StartupBlocker)) throw new InvalidOperationException("Release check could not relinquish its blocker.");
    }

    /// <summary>Returns the isolated page, startup and batch accelerator strings.</summary>
    [JsFunction] public static string[] GetKeys() => [Accelerator(PageKey), Accelerator(StartupKey), Accelerator(BatchKey)];
    /// <summary>Reports whether the probe will test physical hotkey delivery using synthetic input.</summary>
    [JsFunction] public static bool TestsInput() => CheckInput;
    /// <summary>Queries managed ownership using the public managed API.</summary>
    [JsFunction] public static Task<bool> IsOwnedByApp(string accelerator) => App.IsGlobalShortcutRegisteredAsync(accelerator);
    /// <summary>Tries to remove the application-owned shortcut through the public managed API.</summary>
    [JsFunction] public static Task<bool> RemoveAppShortcut() => App.UnregisterGlobalShortcutAsync(Accelerator(PageKey));
    /// <summary>Relinquishes the probe's OS-level collision on the UI thread.</summary>
    [JsFunction] public static Task ReleaseBlocker() => Ui(() =>
    {
        if (!UnregisterHotKey(0, PageBlocker)) throw new InvalidOperationException("Page blocker could not be released.");
    });
    /// <summary>Confirms the OS lets an unrelated Win32 owner reserve the page key.</summary>
    [JsFunction] public static Task VerifyPageKeyFree() => Ui(() => VerifyFree(PageKey));
    /// <summary>Confirms the OS can reserve the third accelerator after rollback or release.</summary>
    [JsFunction] public static Task VerifyBatchKeyFree() => Ui(() => VerifyFree(BatchKey));
    /// <summary>Signals the peer document to test isolation.</summary>
    [JsFunction] public static void SignalRegistration() => Registered.TrySetResult();
    /// <summary>Waits for the main document to register its accelerator.</summary>
    [JsFunction] public static Task WaitForRegistration() => Registered.Task.WaitAsync(TimeSpan.FromSeconds(10));
    /// <summary>Records success in one of the independent documents.</summary>
    [JsFunction] public static void ReportBoundary(string name) => (name == "peer" ? Peer : Denied).TrySetResult();
    /// <summary>Waits for both documents and brings the probe to the foreground.</summary>
    [JsFunction] public static async Task PrepareMain()
    {
        await Task.WhenAll(Peer.Task, Denied.Task).WaitAsync(TimeSpan.FromSeconds(10));
        App.GetWindow("peer").Close();
        App.GetWindow("denied").Close();
        if (CheckInput) App.GetWindow("main").Focus();
    }
    /// <summary>Registers two shortcuts with the public managed batch API.</summary>
    [JsFunction] public static Task RegisterManaged() =>
        App.RegisterGlobalShortcutsAsync([Accelerator(PageKey), Accelerator(BatchKey)], combo =>
        {
            if (combo == Accelerator(PageKey)) Interlocked.Increment(ref managedPresses);
        }, combo =>
        {
            if (combo == Accelerator(PageKey)) Interlocked.Increment(ref managedReleases);
        });
    /// <summary>Lists the keys registered through the managed API.</summary>
    [JsFunction] public static Task<string[]> ListManaged() => App.GetRegisteredGlobalShortcutsAsync();
    /// <summary>Releases the managed batch key and a duplicate alias in one call.</summary>
    [JsFunction] public static Task<int> RemoveManagedBatchKey() =>
        App.UnregisterGlobalShortcutsAsync([Accelerator(BatchKey), Accelerator(BatchKey).ToLowerInvariant()]);
    /// <summary>Releases the app-owned set using the managed API.</summary>
    [JsFunction] public static Task<int> RemoveAllManaged() => App.UnregisterAllGlobalShortcutsAsync();
    /// <summary>Reports the number of presses the named managed callback observed.</summary>
    [JsFunction] public static int ManagedPressCount(bool startup) =>
        startup ? Volatile.Read(ref startupPresses) : Volatile.Read(ref managedPresses);
    /// <summary>Reports the number of releases the named managed callback observed.</summary>
    [JsFunction] public static int ManagedReleaseCount(bool startup) =>
        startup ? Volatile.Read(ref startupReleases) : Volatile.Read(ref managedReleases);
    /// <summary>Presses the preselected accelerator after confirming the isolated app owns the foreground.</summary>
    [JsFunction] public static async Task Press(bool startup)
    {
        var key = startup ? StartupKey : PageKey;
        App.GetWindow("main").Focus();
        for (var attempt = 0; attempt < 30; attempt++)
        {
            var pressed = false;
            await Ui(() => pressed = PressIfForeground(key));
            if (pressed) return;
            await Task.Delay(50);
        }
        throw new InvalidOperationException("Synthetic input refused because the probe was not the foreground window.");
    }
    /// <summary>Writes an observation to the probe output.</summary>
    [JsFunction] public static void Checkpoint(string observation) { Console.WriteLine(observation); Smoke.WaitingFor(observation); }
    /// <summary>Records the terminal outcome and quits the fixture.</summary>
    [JsFunction] public static void Finish(string? error) { if (error is null) Smoke.Pass(); else Smoke.Fail(error); }

    private static Task Ui(Action action)
    {
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        App.Dispatch(() =>
        {
            try { action(); done.TrySetResult(); }
            catch (Exception error) { done.TrySetException(error); }
        });
        return done.Task.WaitAsync(TimeSpan.FromSeconds(5));
    }

    private static bool PressIfForeground(ushort key)
    {
        var foreground = GetForegroundWindow();
        GetWindowThreadProcessId(foreground, out var process);
        if (process != Environment.ProcessId) return false;
        var title = new StringBuilder(160);
        GetWindowText(foreground, title, title.Capacity);
        if (title.ToString() != MainTitle) return false;

        ushort[] keys = [0x11, 0x12, 0x10, key];
        ushort[] guardedKeys = [.. keys, 0x5B, 0x5C];
        if (guardedKeys.Any(code => (GetAsyncKeyState(code) & 0x8000) != 0))
            throw new InvalidOperationException("Synthetic input refused while an accelerator key is held.");
        if (GetForegroundWindow() != foreground) return false;

        var inputs = keys.Select(code => Keystroke(code, 0))
            .Concat(keys.Reverse().Select(code => Keystroke(code, 2))).ToArray();
        var sent = SendInput((uint)inputs.Length, inputs, Marshal.SizeOf<Input>());
        if (sent == inputs.Length) return true;
        if (sent > 0 && GetForegroundWindow() == foreground)
        {
            var releases = sent <= keys.Length
                ? keys.Take((int)sent).Reverse().Select(code => Keystroke(code, 2)).ToArray()
                : inputs.Skip((int)sent).ToArray();
            SendInput((uint)releases.Length, releases, Marshal.SizeOf<Input>());
        }
        throw new InvalidOperationException($"Windows accepted {sent} of {inputs.Length} synthetic keystrokes.");
    }

    private static Input Keystroke(ushort key, uint flags) =>
        new() { Type = 1, Details = new() { Keyboard = new() { Key = key, Flags = flags } } };

    [StructLayout(LayoutKind.Sequential)] private struct Input { public uint Type; public InputData Details; }
    [StructLayout(LayoutKind.Explicit)] private struct InputData
    {
        [FieldOffset(0)] public KeyboardInput Keyboard;
        [FieldOffset(0)] public MouseInput Mouse;
    }
    [StructLayout(LayoutKind.Sequential)] private struct KeyboardInput
    {
        public ushort Key, Scan;
        public uint Flags, Time;
        public nuint ExtraInfo;
    }
    [StructLayout(LayoutKind.Sequential)] private struct MouseInput
    {
        public int X, Y;
        public uint Data, Flags, Time;
        public nuint ExtraInfo;
    }

    [DllImport("user32.dll")] private static extern bool RegisterHotKey(nint owner, int id, uint modifiers, uint key);
    [DllImport("user32.dll")] private static extern bool UnregisterHotKey(nint owner, int id);
    [DllImport("user32.dll")] private static extern nint GetForegroundWindow();
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(nint owner, out uint process);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetWindowText(nint owner, StringBuilder title, int maximum);
    [DllImport("user32.dll")] private static extern short GetAsyncKeyState(int key);
    [DllImport("user32.dll", SetLastError = true)] private static extern uint SendInput(uint count, Input[] inputs, int size);
}
'@
Set-Content -LiteralPath "$probe/frontend/index.html" @'
<!doctype html>
<html lang="en">
<head><meta charset="utf-8"><title>Shortcut probe</title></head>
<body>
<p>Testing isolated Windows global shortcuts.</p>
<script type="module">
import {
  desktop, getKeys, testsInput, isOwnedByApp, removeAppShortcut, releaseBlocker, verifyPageKeyFree,
  verifyBatchKeyFree, signalRegistration, waitForRegistration, reportBoundary, prepareMain,
  registerManaged, listManaged, removeManagedBatchKey, removeAllManaged,
  managedPressCount, managedReleaseCount, press, checkpoint, finish
} from './sharpite/bindings.js';

const shortcuts = desktop.shortcuts;
const [pageKey, startupKey, batchKey] = await getKeys();
const checkInput = await testsInput();
const name = (await desktop.window.getState()).name;
const delay = ms => new Promise(resolve => setTimeout(resolve, ms));
function require(condition, label) { if (!condition) throw new Error(label); }
async function reject(operation, code, label) {
  try { await operation(); } catch (error) {
    require(error.message === code, `${label}: expected ${code}, observed ${error.message}`);
    return;
  }
  throw new Error(label + ': operation was allowed');
}
async function reach(callback, label) {
  for (let attempt = 0; attempt < 40; attempt++) {
    if (await callback()) return;
    await delay(50);
  }
  throw new Error(label);
}

try {
  if (name === 'denied') {
    await reject(() => shortcuts.isRegistered(pageKey), 'forbidden', 'lookup without grant');
    await reject(() => shortcuts.list(), 'forbidden', 'list without grant');
    await reject(() => shortcuts.registerMany([batchKey]), 'forbidden', 'batch without grant');
    await reportBoundary(name);
  } else if (name === 'peer') {
    await waitForRegistration();
    require(!await shortcuts.isRegistered(pageKey), 'peer document observed another registration');
    require(!await shortcuts.unregister(pageKey), 'peer document removed another registration');
    require((await shortcuts.list()).length === 0 && await shortcuts.unregisterAll() === 0,
      'peer document listed or released shortcuts owned by the main document');
    require(await shortcuts.unregisterMany([pageKey, startupKey]) === 0, 'peer batch removed a shortcut owned elsewhere');
    await reportBoundary(name);
  } else if (!sessionStorage.getItem('secondDocument')) {
    require(await isOwnedByApp(startupKey), 'startup registration missing');
    require(!await shortcuts.isRegistered(startupKey), 'page observed app-owned startup registration');
    require(!await shortcuts.unregister(startupKey), 'page removed app-owned startup registration');
    await reject(() => shortcuts.register(pageKey), 'desktop_unavailable', 'native registration collision');
    require(!await shortcuts.isRegistered(pageKey), 'failed OS registration remained visible');
    await reject(() => shortcuts.registerMany([batchKey, pageKey]), 'desktop_unavailable', 'native batch collision');
    require((await shortcuts.list()).length === 0, 'failed batch left a registered shortcut');
    await verifyBatchKeyFree();
    await reject(() => shortcuts.registerMany([batchKey, batchKey.toLowerCase()]), 'call_failed', 'duplicate batch alias');
    await reject(() => shortcuts.registerMany([batchKey, 1]), 'call_failed', 'batch argument type');
    await reject(() => shortcuts.registerMany(Array(129).fill(batchKey)), 'call_failed', 'batch size limit');
    await shortcuts.registerMany([]);
    require((await shortcuts.list()).length === 0, 'a rejected or empty batch changed ownership');
    await releaseBlocker();

    await shortcuts.register(pageKey);
    const alias = pageKey.replace('Ctrl', 'control').replaceAll('+', ' + ').toLowerCase();
    require(await shortcuts.isRegistered(alias), 'page registration past alias normalization missing');
    require(!await isOwnedByApp(pageKey), 'app observed document-owned registration');
    require(!await removeAppShortcut(), 'app removed document-owned registration through its managed API');
    await reject(() => shortcuts.register(alias), 'call_failed', 'duplicate canonical key');
    await signalRegistration();
    await prepareMain();
    await checkpoint(`Verified ${startupKey} startup ownership and ${pageKey} OS and in-app collisions, lookup and page isolation.`);

    if (checkInput) {
      const seen = [];
      shortcuts.onPressed(accelerator => seen.push('pressed:' + accelerator));
      shortcuts.onReleased(accelerator => seen.push('released:' + accelerator));
      await delay(125);
      await press(false);
      await reach(() => seen.length >= 2, 'page shortcut did not emit press and release');
      await delay(150);
      require(seen.join() === 'pressed:' + pageKey + ',released:' + pageKey, 'page callback order, count or accelerator differed');
      await press(true);
      await reach(async () => await managedPressCount(true) === 1, 'startup shortcut did not trigger');
      await reach(async () => await managedReleaseCount(true) === 1, 'startup shortcut did not release');
      require(seen.length === 2, 'page received a managed shortcut event');
      await checkpoint('Verified ordered document press/release and separate startup callbacks.');
    }
    require(await shortcuts.unregister(alias), 'page could not release its key');
    require(!await shortcuts.isRegistered(pageKey) && !await shortcuts.unregister(pageKey), 'released page registration persisted');
    await verifyPageKeyFree();
    await shortcuts.registerMany([alias, batchKey]);
    const listed = await shortcuts.list();
    require(listed.length === 2 && listed.includes(alias) && listed.includes(batchKey), 'batch listing did not preserve spelling or scope');
    await reject(() => shortcuts.unregisterMany([batchKey, 'invalid']), 'call_failed', 'batch removal validation');
    require(await shortcuts.isRegistered(batchKey), 'invalid batch removal mutated a valid registration');
    require(await shortcuts.unregisterMany([startupKey, pageKey, alias]) === 1, 'batch removal did not count distinct owned keys');
    require(await shortcuts.unregisterAll() === 1 && (await shortcuts.list()).length === 0, 'bulk release did not clear the page');
    require(await isOwnedByApp(startupKey), 'bulk release cleared an app-owned shortcut');
    await verifyBatchKeyFree();
    await shortcuts.register(pageKey);
    await checkpoint('Verified batch rollback, listing, release counts and native unregister.');
    sessionStorage.setItem('secondDocument', 'yes');
    location.reload();
  } else {
    require(!await shortcuts.isRegistered(pageKey), 'retired document’s key remains visible');
    await verifyPageKeyFree();
    await shortcuts.register(pageKey);
    require(await shortcuts.isRegistered(pageKey), 'new document could not register retired key');
    require(await shortcuts.unregister(pageKey), 'new document could not release key');
    await registerManaged();
    require(await isOwnedByApp(pageKey), 'dynamic managed registration missing');
    const managed = await listManaged();
    require(managed.length === 3 && managed.includes(batchKey), 'managed batch lookup missed a registration');
    require(await removeManagedBatchKey() === 1, 'managed batch removal counted aliases twice');
    await verifyBatchKeyFree();
    require(!await shortcuts.isRegistered(pageKey), 'page observed dynamic managed registration');
    require(!await shortcuts.unregister(pageKey), 'page removed dynamic managed registration');
    if (checkInput) {
      await press(false);
      await reach(async () => await managedPressCount(false) === 1, 'dynamic managed shortcut did not trigger');
      await reach(async () => await managedReleaseCount(false) === 1, 'dynamic managed shortcut did not release');
      await delay(100);
      require(await managedPressCount(false) === 1 && await managedReleaseCount(false) === 1,
        'dynamic managed shortcut duplicated a callback');
      await checkpoint('Verified dynamic managed press and release callbacks.');
    }
    require(await removeAllManaged() === 2 && (await listManaged()).length === 0,
      'managed bulk release did not clear app-owned shortcuts');
    await verifyPageKeyFree();
    await registerManaged();
    await checkpoint('Verified native release on navigation, managed bulk release and re-registration.');
    await finish(null);
  }
} catch (error) { await finish(`${name} ${String(error)}`); }
</script>
</body>
</html>
'@

# Only the probe process receives the isolated WebView2 profile override.
$properties = @(if ($Chromium) { '-p:SharpiteBundleChromium=true' })
dotnet build "$probe/ShortcutProbe.csproj" -c Release -m:1 -p:UseSharedCompilation=false -v:q @properties
$originalProfile = $env:WEBVIEW2_USER_DATA_FOLDER
try {
    $env:WEBVIEW2_USER_DATA_FOLDER = "$probe/profile"
    $exe = "$probe/bin/Release/net11.0/ShortcutProbe.exe"
    $marker = "$probe/accelerators.txt"
    $options = @($key, $marker)
    if ($SkipInput) { $options += '--skip-input' }
    if ($Chromium) { $options += '--chromium' }
    Invoke-SharpiteSmoke $exe $options -TimeoutSeconds 60
    Invoke-SharpiteSmoke $exe @('--verify-free', $marker) -TimeoutSeconds 10
} finally {
    $env:WEBVIEW2_USER_DATA_FOLDER = $originalProfile
}
