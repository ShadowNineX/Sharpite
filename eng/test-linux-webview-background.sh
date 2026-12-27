#!/usr/bin/env bash
set -euo pipefail
# Run in a graphical Linux session with the normal GTK/WebKit development tools.
root=$(cd "$(dirname "$0")/.." && pwd)
probe="$root/artifacts/webview-background-$(python3 -c 'import uuid; print(uuid.uuid4().hex)')"
mkdir -p "$probe/frontend" "$probe/profile/"{data,cache,config,state,tmp}
cat > "$probe/BackgroundProbe.csproj" <<'EOF'
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup><OutputType>Exe</OutputType></PropertyGroup>
  <ItemGroup><ProjectReference Include="../../src/Sharpite/Sharpite.csproj" /></ItemGroup>
  <Import Project="../../src/Sharpite.Build/Sharpite.targets" />
</Project>
EOF
cat > "$probe/Program.cs" <<'EOF'
using System.Reflection;
using System.Runtime.InteropServices;
using Sharpite;

using var app = SharpiteApp.CreateBuilder(args)
    .Identity("org.sharpite.probe.background." + Guid.NewGuid().ToString("N"), "Background probe")
    .MainWindow(w => w.Profile("shared").TransparentBackground())
    .Window("peer", w => w.Profile("shared"))
    .Build();
Probe.App = app;
Environment.ExitCode = 1;
using var deadline = new Timer(_ => { Console.Error.WriteLine("Timed out waiting for background probe"); app.Quit(); }, null, TimeSpan.FromSeconds(45), Timeout.InfiniteTimeSpan);
app.Error += error => { Console.Error.WriteLine(error.Message); app.Quit(); };
app.Run();

/// <summary>Starts the fixture once both independent pages load.</summary>
public static class Probe
{
    internal static SharpiteApp App = null!;
    private static int loaded;
    [DllImport("sharpite_native", EntryPoint = "sp_test_webview_background_color")]
    private static extern long Background(int id);
    [DllImport("sharpite_native", EntryPoint = "sp_test_window_background_color")]
    private static extern long WindowBackground(int id);
    [DllImport("sharpite_native", EntryPoint = "sp_test_window_background_visual")]
    private static extern int WindowVisual(int id);
    private static int Id(Window w) => (int)typeof(Window).GetProperty("Id", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(w)!;
    private static Task<(long, long)> Read(Window a, Window b)
    {
        var result = new TaskCompletionSource<(long, long)>(TaskCreationOptions.RunContinuationsAsynchronously);
        App.Dispatch(() => { try { result.SetResult((Background(Id(a)), Background(Id(b)))); } catch (Exception e) { result.SetException(e); } });
        return result.Task;
    }
    private static Task<(long, long, int)> ReadWindows(Window a, Window b)
    {
        var result = new TaskCompletionSource<(long, long, int)>(TaskCreationOptions.RunContinuationsAsynchronously);
        App.Dispatch(() => { try { result.SetResult((WindowBackground(Id(a)), WindowBackground(Id(b)), WindowVisual(Id(a)))); } catch (Exception e) { result.SetException(e); } });
        return result.Task;
    }
    /// <summary>Reports that one test page loaded.</summary>
    [JsFunction] public static void Ready()
    {
        if (Interlocked.Increment(ref loaded) == 2) _ = Task.Run(Run);
    }
    private static async Task Run()
    {
        try
        {
            var a = App.MainWindow;
            var b = App.GetWindow("peer");
            var nativeDefault = await ReadWindows(a, b);
            if (nativeDefault.Item1 != -1 || nativeDefault.Item2 != -1) throw new Exception("Native defaults were modified");
            await a.SetWindowBackgroundColorAsync(17, 34, 51);
            await b.SetWindowBackgroundColorAsync(170, 187, 204);
            var nativeOpaque = await ReadWindows(a, b);
            if (nativeOpaque.Item1 != 0x112233ffL || nativeOpaque.Item2 != 0xaabbccffL) throw new Exception("Native window colors are incorrect");
            try { await b.SetWindowBackgroundColorAsync(0, 0, 0, 0); throw new Exception("Opaque window accepted transparent native background"); }
            catch (InvalidOperationException) { }
            if (nativeOpaque.Item3 == 1)
            {
                await a.SetWindowBackgroundColorAsync(34, 68, 102, 128);
                var nativeAlpha = await ReadWindows(a, b);
                if (nativeAlpha.Item1 != 0x22446680L || nativeAlpha.Item2 != 0xaabbccffL) throw new Exception("Native alpha or peer color is incorrect");
                Console.WriteLine("PASS: GTK RGBA visual available; managed nonopaque window color accepted");
            }
            else
            {
                try { await a.SetWindowBackgroundColorAsync(34, 68, 102, 128); throw new Exception("Unavailable RGBA visual accepted nonopaque color"); }
                catch (InvalidOperationException) { }
                Console.WriteLine("PASS: GTK RGBA visual unavailable; managed nonopaque window color rejected");
            }
            Console.WriteLine("PASS: managed native window backgrounds are isolated and peer transparency is rejected");
            var before = await Read(a, b);
            if (before != (0L, 0xffffffffL)) throw new Exception($"Unexpected default properties: {before}");
            await a.SetWebViewBackgroundColorAsync(17, 34, 51, 128);
            if (await Read(a, b) != (0x11223380L, 0xffffffffL)) throw new Exception("First color or peer changed incorrectly");
            await b.SetWebViewBackgroundColorAsync(170, 187, 204);
            if (await Read(a, b) != (0x11223380L, 0xaabbccffL)) throw new Exception("Peer color or first window changed incorrectly");
            try { await b.SetWebViewBackgroundColorAsync(0, 0, 0, 0); throw new Exception("Opaque window accepted transparent color"); }
            catch (InvalidOperationException) { }
            await a.SetWebViewBackgroundColorAsync(0, 0, 0, 0);
            if (await Read(a, b) != (0L, 0xaabbccffL)) throw new Exception("Transparent color or peer changed incorrectly");
            Console.WriteLine("PASS: both pages loaded; independent WebKit background properties and transparency validation");
            Environment.ExitCode = 0;
        }
        catch (Exception e) { Console.Error.WriteLine(e); }
        finally { App.Quit(); }
    }
}
EOF
cat > "$probe/frontend/index.html" <<'EOF'
<!doctype html><meta charset="utf-8"><style>html,body{background:transparent}</style>
<script type="module">import { ready } from '/sharpite/bindings.js'; ready();</script>
EOF
export DOTNET_GENERATE_ASPNET_CERTIFICATE=false
native=${1:-"$probe/native/debug"}
if [ "$#" -eq 0 ]; then
  CARGO_TARGET_DIR="$probe/native" cargo build --locked --manifest-path "$root/rust/Cargo.toml" --lib --features webview-background-test
fi
dotnet build "$probe/BackgroundProbe.csproj" -c Debug --artifacts-path "$probe/build" -p:_SpNative="$native" -p:UseSharedCompilation=false -m:1 -v:q
export XDG_DATA_HOME="$probe/profile/data" XDG_CACHE_HOME="$probe/profile/cache" XDG_CONFIG_HOME="$probe/profile/config" XDG_STATE_HOME="$probe/profile/state" TMPDIR="$probe/profile/tmp"
timeout 60 "$probe/build/bin/BackgroundProbe/debug/BackgroundProbe"
