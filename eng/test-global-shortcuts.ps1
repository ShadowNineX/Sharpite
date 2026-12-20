#Requires -Version 7.3
$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
if (!$IsWindows) { throw 'This global shortcut probe requires an interactive Windows session with WebView2.' }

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
            Console.WriteLine("PASS: Win32 released both remaining accelerators after application shutdown.");
            return;
        }

        var keyId = Guid.ParseExact(args[0], "N").ToString("N");
        ShortcutProbe.MainTitle = $"Sharpite Shortcut Probe {keyId}";
        ShortcutProbe.PageKey = ShortcutProbe.Reserve();
        ShortcutProbe.StartupKey = ShortcutProbe.Reserve(ShortcutProbe.PageKey);
        ShortcutProbe.ReleaseStartupBlocker();
        File.WriteAllLines(args[1], [ShortcutProbe.PageKey.ToString(), ShortcutProbe.StartupKey.ToString()]);

        var builder = SharpiteApp.CreateBuilder(args).Identity("org.sharpite.probe.shortcuts." + keyId, "Shortcut probe")
            .CaptureFrontendErrors()
            .GlobalShortcut(ShortcutProbe.Accelerator(ShortcutProbe.StartupKey), ShortcutProbe.StartupPressed)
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
                Console.WriteLine("PASS: global shortcuts through Windows WebView2.");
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
    internal static string MainTitle = "";
    internal static ushort PageKey;
    internal static ushort StartupKey;
    internal static SharpiteApp App = null!;
    internal static SmokeTest Smoke = null!;

    internal static string Accelerator(ushort key) => $"Ctrl+Alt+Shift+F{key - 0x6F}";
    internal static void StartupPressed() => Interlocked.Increment(ref startupPresses);

    internal static ushort Reserve(ushort exclude = 0)
    {
        foreach (var number in new[] { 18, 19, 20, 21, 22, 23, 24, 13, 14, 15, 16, 17 })
        {
            var key = (ushort)(0x6F + number);
            if (key == exclude) continue;
            if (RegisterHotKey(0, exclude == 0 ? PageBlocker : StartupBlocker, Modifiers, key)) return key;
        }
        throw new InvalidOperationException("No available rare shortcut for the isolated probe.");
    }

    internal static void ReleaseStartupBlocker()
    {
        if (!UnregisterHotKey(0, StartupBlocker)) throw new InvalidOperationException("Startup blocker could not be released.");
    }

    internal static void VerifyFree(ushort key)
    {
        if (!RegisterHotKey(0, StartupBlocker, Modifiers, key)) throw new InvalidOperationException($"{Accelerator(key)} is still occupied.");
        if (!UnregisterHotKey(0, StartupBlocker)) throw new InvalidOperationException("Release check could not relinquish its blocker.");
    }

    /// <summary>Returns the isolated page and managed accelerator strings.</summary>
    [JsFunction] public static string[] GetKeys() => [Accelerator(PageKey), Accelerator(StartupKey)];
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
        App.GetWindow("main").Focus();
    }
    /// <summary>Registers a managed shortcut with the public managed API.</summary>
    [JsFunction] public static Task RegisterManaged() =>
        App.RegisterGlobalShortcutAsync(Accelerator(PageKey), () => Interlocked.Increment(ref managedPresses));
    /// <summary>Reports the number of presses the named managed callback observed.</summary>
    [JsFunction] public static int ManagedPressCount(bool startup) =>
        startup ? Volatile.Read(ref startupPresses) : Volatile.Read(ref managedPresses);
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
<p>Testing two isolated Windows global shortcuts.</p>
<script type="module">
import {
  desktop, getKeys, isOwnedByApp, removeAppShortcut, releaseBlocker, verifyPageKeyFree,
  signalRegistration, waitForRegistration, reportBoundary, prepareMain, registerManaged,
  managedPressCount, press, checkpoint, finish
} from './sharpite/bindings.js';

const shortcuts = desktop.shortcuts;
const [pageKey, startupKey] = await getKeys();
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
    await reportBoundary(name);
  } else if (name === 'peer') {
    await waitForRegistration();
    require(!await shortcuts.isRegistered(pageKey), 'peer document observed another registration');
    require(!await shortcuts.unregister(pageKey), 'peer document removed another registration');
    await reportBoundary(name);
  } else if (!sessionStorage.getItem('secondDocument')) {
    require(await isOwnedByApp(startupKey), 'startup registration missing');
    require(!await shortcuts.isRegistered(startupKey), 'page observed app-owned startup registration');
    require(!await shortcuts.unregister(startupKey), 'page removed app-owned startup registration');
    await reject(() => shortcuts.register(pageKey), 'desktop_unavailable', 'native registration collision');
    require(!await shortcuts.isRegistered(pageKey), 'failed OS registration remained visible');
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

    const seen = [];
    shortcuts.onPressed(accelerator => seen.push(accelerator));
    await delay(125);
    await press(false);
    await reach(() => seen.length > 0, 'page shortcut did not emit');
    await delay(150);
    require(seen.length === 1 && seen[0] === pageKey, 'page callback count or accelerator payload differed');
    await press(true);
    await reach(async () => await managedPressCount(true) === 1, 'startup shortcut did not trigger');
    require(seen.length === 1, 'page received the managed shortcut event');
    require(await shortcuts.unregister(alias), 'page could not release its key');
    require(!await shortcuts.isRegistered(pageKey) && !await shortcuts.unregister(pageKey), 'released page registration persisted');
    await verifyPageKeyFree();
    await shortcuts.register(pageKey);
    await checkpoint('Verified exact one document event and separate startup callback, then native release on unregister.');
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
    require(!await shortcuts.isRegistered(pageKey), 'page observed dynamic managed registration');
    require(!await shortcuts.unregister(pageKey), 'page removed dynamic managed registration');
    await press(false);
    await reach(async () => await managedPressCount(false) === 1, 'dynamic managed shortcut did not trigger');
    await delay(100);
    require(await managedPressCount(false) === 1, 'dynamic managed shortcut duplicate press');
    await checkpoint('Verified native release on navigation, re-registration and dynamic managed callback.');
    await finish(null);
  }
} catch (error) { await finish(`${name} ${String(error)}`); }
</script>
</body>
</html>
'@

# Only the probe process receives the isolated WebView2 profile override.
dotnet build "$probe/ShortcutProbe.csproj" -c Release -m:1 -p:UseSharedCompilation=false -v:q
$originalProfile = $env:WEBVIEW2_USER_DATA_FOLDER
try {
    $env:WEBVIEW2_USER_DATA_FOLDER = "$probe/profile"
    $exe = "$probe/bin/Release/net11.0/ShortcutProbe.exe"
    $marker = "$probe/accelerators.txt"
    Invoke-SharpiteSmoke $exe @($key, $marker) -TimeoutSeconds 60
    Invoke-SharpiteSmoke $exe @('--verify-free', $marker) -TimeoutSeconds 10
} finally {
    $env:WEBVIEW2_USER_DATA_FOLDER = $originalProfile
}
