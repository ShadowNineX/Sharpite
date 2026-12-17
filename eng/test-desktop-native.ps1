param([string]$Adapter = (Join-Path $PSScriptRoot '../artifacts/native/win-x64/sharpite_native.dll'))
$ErrorActionPreference = 'Stop'

if (-not $IsWindows) { throw 'This test requires Windows.' }
$adapterPath = (Resolve-Path -LiteralPath $Adapter).Path
$iconPath = (Resolve-Path -LiteralPath (Join-Path $PSScriptRoot '../src/Sharpite.Build/sharpite.ico')).Path

Add-Type -TypeDefinition @'
using System;
using System.IO;
using System.Runtime.InteropServices;

public static class SharpiteDesktopNativeTest
{
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int EventCallback(int id, int kind, IntPtr value, IntPtr source);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void AssetCallback(int id, IntPtr url, IntPtr ctx, IntPtr reply);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int Init(EventCallback events, AssetCallback assets);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int Version();
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int CreateShell(int id, string title, int width, int height, string url, string script,
        int transparent, int borderless, string profile, int theme);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int Extra(int id, int feature, int value, string text);
    [DllImport("dwmapi.dll")]
    private static extern int DwmGetWindowAttribute(IntPtr window, int attribute, out int value, int size);
    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr window, int attribute, ref int value, int size);
    [StructLayout(LayoutKind.Sequential)]
    private struct Contrast { public int Size, Flags; public IntPtr Scheme; }
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool SystemParametersInfo(uint action, int size, ref Contrast contrast, uint flags);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int Startup([MarshalAs(UnmanagedType.LPUTF8Str)] string shortcut,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string target, int enable);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int Icon([MarshalAs(UnmanagedType.LPUTF8Str)] string path);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int Hotkey(int index, int modifiers, [MarshalAs(UnmanagedType.LPUTF8Str)] string key);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void VoidCall();
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int Tray([MarshalAs(UnmanagedType.LPUTF8Str)] string tip,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string icon, [MarshalAs(UnmanagedType.LPUTF8Str)] string menu);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr FindWindowEx(IntPtr parent, IntPtr after, string cls, string name);
    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr handle, out uint pid);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern uint RegisterWindowMessage(string name);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr SendMessage(IntPtr handle, uint message, IntPtr wp, IntPtr lp);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr GetModuleHandle(string name);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr CreateWindowEx(uint ex, string cls, string name, uint style, int x, int y,
        int width, int height, IntPtr parent, IntPtr menu, IntPtr instance, IntPtr data);
    [DllImport("user32.dll")]
    private static extern bool DestroyWindow(IntPtr window);

    private static void CheckTitleBars(IntPtr library)
    {
        const int titleBar = 8, system = 0, light = 1, dark = 2, immersiveDark = 20;
        var create = Export<CreateShell>(library, "sp_create_window");
        var extra = Export<Extra>(library, "sp_extra");
        var name = "Sharpite frame " + Environment.ProcessId;
        Equal("create system window", create(1, name, 400, 200, "about:blank", "", 0, 0, "", system), 1);
        Equal("create pinned window", create(2, name + " dark", 400, 200, "about:blank", "", 0, 0, "", dark), 1);
        var first = FindWindowEx(IntPtr.Zero, IntPtr.Zero, "SharpiteWindow", name);
        var second = FindWindowEx(IntPtr.Zero, IntPtr.Zero, "SharpiteWindow", name + " dark");
        if (first == IntPtr.Zero || second == IntPtr.Zero) throw new Exception("Test title bars unavailable.");
        Equal("reject invalid appearance", extra(1, titleBar, 3, ""), 0);
        if (DwmGetWindowAttribute(first, immersiveDark, out int initial, sizeof(int)) != 0)
        {
            Console.WriteLine("SKIP title bar readback: DWM does not expose immersive dark mode");
            return;
        }
        var contrast = new Contrast { Size = Marshal.SizeOf<Contrast>() };
        int darkValue = SystemParametersInfo(0x0042, contrast.Size, ref contrast, 0) && (contrast.Flags & 1) != 0 ? 0 : 1;
        int expected = Export<Version>(library, "sp_theme")() == 1 ? darkValue : 0;
        Equal("follow Windows on creation", initial, expected);
        void Check(IntPtr handle, int wanted)
        {
            Equal("read native frame", DwmGetWindowAttribute(handle, immersiveDark, out int value, sizeof(int)), 0);
            Equal("native frame appearance", value, wanted);
        }
        Check(second, darkValue);
        Equal("force light", extra(2, titleBar, light, ""), 1);
        Check(second, 0);
        Equal("force dark", extra(1, titleBar, dark, ""), 1);
        Check(first, darkValue);
        Check(second, 0);
        Equal("resume system", extra(1, titleBar, system, ""), 1);
        Check(first, expected);
        // Disturb only the test windows, without changing the user's settings.
        int opposite = 1 - expected, one = 1;
        Equal("simulate stale system frame", DwmSetWindowAttribute(first, immersiveDark, ref opposite, sizeof(int)), 0);
        Equal("simulate stale light frame", DwmSetWindowAttribute(second, immersiveDark, ref one, sizeof(int)), 0);
        SendMessage(first, 0x001A, IntPtr.Zero, IntPtr.Zero); // WM_SETTINGCHANGE
        SendMessage(second, 0x031A, IntPtr.Zero, IntPtr.Zero); // WM_THEMECHANGED
        Check(first, expected);
        Check(second, 0);
    }

    private static void CheckTray(IntPtr library, string icon, string directory, Func<int> ready, Func<int> lost)
    {
        var tray = Export<Tray>(library, "sp_tray");
        uint taskbar = RegisterWindowMessage("TaskbarCreated");
        var dispatcher = IntPtr.Zero;
        while ((dispatcher = FindWindowEx(IntPtr.Zero, dispatcher, "SharpiteWindow", "")) != IntPtr.Zero) {
            GetWindowThreadProcessId(dispatcher, out uint pid);
            if (pid == Environment.ProcessId) break;
        }
        if (dispatcher == IntPtr.Zero || taskbar == 0) throw new Exception("Test dispatcher unavailable.");
        Equal("invalid tray icon", tray("Sharpite test", Path.Combine(directory, "missing.ico"), "Exit"), 0);
        SendMessage(dispatcher, taskbar, IntPtr.Zero, IntPtr.Zero);
        Equal("failed tray setup left no registration", ready() + lost(), 0);
        Equal("register test tray icon", tray("Sharpite test", icon, "Exit"), 1);
        var peer = CreateWindowEx(0, "SharpiteWindow", "Second test window", 0, 0, 0, 0, 0,
            IntPtr.Zero, IntPtr.Zero, GetModuleHandle(null), IntPtr.Zero);
        if (peer == IntPtr.Zero) throw new Exception("Failed to create a second window.");
        try {
            // Target only this process's windows, never broadcast to the desktop.
            SendMessage(dispatcher, taskbar, IntPtr.Zero, IntPtr.Zero);
            SendMessage(peer, taskbar, IntPtr.Zero, IntPtr.Zero);
            Equal("one tray owner after TaskbarCreated", ready(), 1);
            Equal("tray registration retained", lost(), 0);
        } finally { DestroyWindow(peer); }
    }

    private static T Export<T>(IntPtr library, string name) where T : Delegate =>
        Marshal.GetDelegateForFunctionPointer<T>(NativeLibrary.GetExport(library, name));

    private static void Equal(string label, int actual, int expected)
    {
        if (actual != expected) throw new Exception($"{label}: expected {expected}, got {actual}");
        Console.WriteLine($"PASS {label}");
    }

    public static void Run(string adapter, string icon)
    {
        IntPtr library = NativeLibrary.Load(adapter);
        string directory = Path.Combine(Path.GetTempPath(), "sharpite-native-test-" + Guid.NewGuid().ToString("N"));
        string shortcut = Path.Combine(directory, "startup.lnk");
        string invalid = Path.Combine(directory, "invalid.lnk");
        string target = Path.Combine(Environment.SystemDirectory, "notepad.exe");
        string other = Path.Combine(Environment.SystemDirectory, "cmd.exe");
        bool initialized = false;
        int registered = -1;
        int ready = 0, lost = 0;
        EventCallback events = (id, kind, value, source) => {
            if (kind == 10) ready++;
            if (kind == 9) lost++;
            return 0;
        };
        AssetCallback assets = (id, url, ctx, reply) => { };
        var init = Export<Init>(library, "sp_init");
        var quit = Export<VoidCall>(library, "sp_quit");
        var run = Export<VoidCall>(library, "sp_run");
        var startup = Export<Startup>(library, "sp_startup");
        var hotkey = Export<Hotkey>(library, "sp_hotkey");
        try
        {
            Directory.CreateDirectory(directory);
            Equal("ABI version", Export<Version>(library, "sp_abi_version")(), 3);
            // Test real native shells without loading a webview or a CEF child.
            Equal("select shell mode", Export<Version>(library, "sp_chromium_mode")(), 1);
            Equal("initialize", init(events, assets), 1);
            initialized = true;
            Equal("initial shortcut state", startup(shortcut, target, -1), 0);
            Equal("create shortcut", startup(shortcut, target, 1), 1);
            Equal("query shortcut", startup(shortcut, target, -1), 1);
            Equal("reject different target", startup(shortcut, other, 0), -1);
            Equal("shortcut retained after mismatch", startup(shortcut, target, -1), 1);
            Equal("remove shortcut", startup(shortcut, target, 0), 0);
            Equal("query removed shortcut", startup(shortcut, target, -1), 0);
            File.WriteAllText(invalid, "not a shell link");
            Equal("reject invalid shortcut", startup(invalid, target, 0), -1);
            if (File.ReadAllText(invalid) != "not a shell link") throw new Exception("Invalid shortcut was modified");
            var setIcon = Export<Icon>(library, "sp_app_icon_file");
            Equal("load icon", setIcon(icon), 1);
            Equal("reject relative icon", setIcon("relative.ico"), 0);
            Equal("reject missing icon", setIcon(Path.Combine(directory, "missing.ico")), 0);
            CheckTray(library, icon, directory, () => ready, () => lost);
            CheckTitleBars(library);
            Equal("reject invalid hotkey", hotkey(1, 0, "not-a-key"), 0);
            for (int key = 13; key <= 24; key++)
            {
                if (hotkey(42, 7, "F" + key) == 1) { registered = 42; break; }
            }
            if (registered < 0) Console.WriteLine("SKIP hotkey registration: all test combinations are unavailable");
            else
            {
                Console.WriteLine("PASS register hotkey");
                Equal("unregister hotkey", hotkey(registered, 0, null), 1);
                registered = -1;
            }
        }
        finally
        {
            if (registered >= 0) hotkey(registered, 0, null);
            if (File.Exists(shortcut))
            {
                // Only remove a link that the adapter confirms points to our test target.
                if (startup(shortcut, target, 0) != 0) Console.Error.WriteLine("Test shortcut retained: " + shortcut);
            }
            if (File.Exists(invalid)) File.Delete(invalid);
            if (Directory.Exists(directory) && Directory.GetFileSystemEntries(directory).Length == 0) Directory.Delete(directory);
            if (initialized) { quit(); run(); }
            GC.KeepAlive(events);
            GC.KeepAlive(assets);
            // The adapter's dispatch HWND and registered class live until process exit.
            // Keep its window procedure loaded for that lifetime.
        }
    }
}
'@

[SharpiteDesktopNativeTest]::Run($adapterPath, $iconPath)
