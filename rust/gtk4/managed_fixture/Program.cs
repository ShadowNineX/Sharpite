using System.Reflection;
using System.Runtime.InteropServices;
using Sharpite;
using Sharpite.Gtk4.ManagedFixture;

if (!OperatingSystem.IsLinux() || args is not [var path] || !Path.IsPathFullyQualified(path) ||
    Path.GetFileName(path) != "libsharpite_gtk4_lifecycle.so")
    throw new ArgumentException("Supply the absolute path to the private GTK4 managed fixture library.");

var adapter = NativeLibrary.Load(path);
if (!NativeLibrary.TryGetExport(adapter, "sp_abi_version", out _))
    throw new ArgumentException("Build the private GTK4 library with the managed-fixture feature.");
NativeLibrary.SetDllImportResolver(typeof(SharpiteApp).Assembly, (name, _, _) =>
    name == "sharpite_native" ? adapter : nint.Zero);

const string identity = "org.sharpite.probe.gtk4managed";
const string title = "GTK4 managed window";
using var icon = Assembly.GetExecutingAssembly().GetManifestResourceStream("Sharpite.Icon")
    ?? throw new InvalidOperationException("The default Sharpite build icon was not embedded.");
FixtureIcons.SetProgramName(identity);
var iconCheck = Environment.GetEnvironmentVariable("SHARPITE_GTK4_ICON_PROBE");
using var app = SharpiteApp.CreateBuilder([])
    .Identity(identity, "GTK4 managed fixture")
    .UseBackend(WebViewBackend.System)
    .MainWindow(window => window.Title(title).Size(500, 300).Resizable(false))
    .Build();

Exception? failure = null;
int ready = 0, closing = 0, closed = 0;
var firstClose = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
var peerReady = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
app.WindowReady += async window =>
{
    if (window.Name == "icon-peer")
    {
        peerReady.TrySetResult();
        return;
    }
    try
    {
        if (++ready != 1 || window.Name != "main")
            throw new InvalidOperationException("Unexpected window ready callback.");
        window.Closing += (_, e) =>
        {
            if (++closing != 1) return;
            e.Cancel = true;
            firstClose.TrySetResult();
        };
        window.Closed += () => closed++;

        const string peerTitle = "GTK4 managed icon peer";
        var peer = iconCheck == "x11"
            ? app.OpenWindow("icon-peer", options => options.Title(peerTitle).Navigate("/peer.html"))
            : null;
        var state = await window.GetStateAsync();
        if (!state.IsVisible || state.IsResizable || state.Width != 500 || state.Height is <= 0 or > 300)
            throw new InvalidOperationException($"Unexpected native window state: {state}");

        await ManagedFixtureBindings.Received.Task.WaitAsync(TimeSpan.FromSeconds(15));
        if (peer is not null)
        {
            await peerReady.Task.WaitAsync(TimeSpan.FromSeconds(15));
            await FixtureIcons.CheckX11Async(app, window, title, peer, peerTitle, icon);
            peer.Close();
        }
        else if (iconCheck == "wayland-toplevel-icon")
        {
            await FixtureIcons.CheckWaylandAsync(app, window);
        }
        else if (iconCheck == "wayland-no-toplevel-icon")
        {
            if (await window.SetIconAsync() || await app.SetIconAsync())
                throw new InvalidOperationException("A legacy Wayland compositor unexpectedly accepted icon changes.");
            Console.WriteLine("PASS: GTK4 declined runtime icon updates without the Wayland toplevel icon protocol.");
        }
        window.Close();
        await firstClose.Task.WaitAsync(TimeSpan.FromSeconds(10));
        if (!(await window.GetStateAsync()).IsVisible)
            throw new InvalidOperationException("The vetoed window did not remain visible.");
        window.Close();
    }
    catch (Exception error)
    {
        failure = error;
        app.Quit();
    }
};

app.Run();
if (failure is not null)
    throw new InvalidOperationException("GTK4 managed startup fixture failed.", failure);
if (ready != 1 || closing != 2 || closed != 1 || !ManagedFixtureBindings.Received.Task.IsCompletedSuccessfully)
    throw new InvalidOperationException($"Unexpected lifecycle: ready={ready}, closing={closing}, closed={closed}.");
Console.WriteLine("PASS: GTK4 ran SharpiteApp with embedded assets, exchanged generated binding replies, read native window state, and honored a managed close veto before shutdown.");

/// <summary>Generated binding methods for the private GTK4 fixture.</summary>
public static class ManagedFixtureBindings
{
    internal static readonly TaskCompletionSource Received = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>Returns a value for the frontend to acknowledge.</summary>
    [JsFunction]
    public static string Respond(string input) => $"managed received {input}";

    /// <summary>Checks that the frontend received the generated reply.</summary>
    [JsFunction]
    public static void Acknowledge(string reply)
    {
        if (reply != "managed received fixture")
            throw new ArgumentException("Unexpected generated reply.", nameof(reply));
        if (!Received.TrySetResult())
            throw new InvalidOperationException("The frontend acknowledged more than once.");
    }
}
