using System.Runtime.InteropServices;
using Sharpite;
using Sharpite.Samples;

bool windows = OperatingSystem.IsWindows();
if ((!windows && !OperatingSystem.IsLinux()) || Environment.GetEnvironmentVariable("SHARPITE_TEST_PRIVATE_DISPLAY") != "1" ||
    (windows && (args.Length != 2 || RuntimeInformation.RuntimeIdentifier != args[0])))
    throw new InvalidOperationException("Run the renderer recovery probe through its isolated desktop harness.");

const string title = "Sharpite renderer recovery fixture";
const string expectedDraft = "Unsaved text from the original renderer";
using var app = SharpiteApp.CreateBuilder()
    .Identity("org.sharpite.probe.renderer-recovery", title)
    .UseBackend(WebViewBackend.System)
    .RecoverWebViews()
    .MainWindow(window => window.Title(title).UsePrivateBrowserSession())
    .Build();
Environment.ExitCode = 1;
using var smoke = new SmokeTest(TimeProvider.System, 25, error =>
{
    if (error is null)
    {
        Console.WriteLine($"PASS: real {(windows ? "WebView2" : "WebKitGTK")} renderer recovery restored the unsaved draft through generated bindings");
        Environment.ExitCode = 0;
    }
    else Console.Error.WriteLine(error);
    app.Quit();
});
Window? original = null;
int retirements = 0;
int losses = 0;
app.Error += error =>
{
    if (error is { Source: "webview", WindowName: "main" } && ++losses == 1) return;
    smoke.Fail($"{error.Source}: {error.Message}");
};
RecoveryProbe.Check = (draft, restored) => app.Dispatch(() =>
{
    try
    {
        if (draft != expectedDraft) throw new InvalidOperationException("The page did not return the expected draft.");
        if (original is null)
        {
            if (restored) throw new InvalidOperationException("The first document unexpectedly restored a draft.");
            smoke.Begin("the replacement renderer to restore the unsaved draft");
            original = app.MainWindow;
            original.Closing += (_, e) => e.Cancel = true;
            original.Closed += () => retirements++;
            RecoveryProbe.Draft = draft;
            if (windows) File.WriteAllText(args[1], "ready");
            else GtkProbe.TerminateRenderer(title);
        }
        else
        {
            if (!restored || ReferenceEquals(app.MainWindow, original) || retirements != 1 || losses != 1)
                throw new InvalidOperationException("The original renderer did not retire exactly once.");
            smoke.Pass();
        }
    }
    catch (Exception ex) { smoke.Fail(ex.Message); }
});
app.Run();

/// <summary>Exposes the in-memory draft to the fixture page.</summary>
public static class RecoveryProbe
{
    internal static string? Draft;
    internal static Action<string, bool>? Check;

    /// <summary>Reads the unsaved draft retained by the application host.</summary>
    [JsFunction]
    public static string? ReadDraft() => Draft;

    /// <summary>Reports the value currently shown in the page input.</summary>
    /// <param name="value">Input value from the active document.</param>
    /// <param name="restored">Whether the input was initialized from the host draft.</param>
    [JsFunction]
    public static void CheckDraft(string value, bool restored) => Check?.Invoke(value, restored);
}

internal static class GtkProbe
{
    // GTK lists only toplevels in this process. Match the fixture's title and
    // WebKit's GType before intentionally terminating that view's renderer.
    internal static void TerminateRenderer(string title)
    {
        nint windows = gtk_window_list_toplevels();
        try
        {
            var matches = Children(windows).Where(window =>
                Marshal.PtrToStringUTF8(gtk_window_get_title(window)) == title).ToArray();
            if (matches.Length != 1) throw new InvalidOperationException("Expected one owned GTK fixture window.");
            nint view = FindWebView(matches[0]);
            if (view == 0) throw new InvalidOperationException("The fixture window has no WebKitGTK view.");
            webkit_web_view_terminate_web_process(view);
        }
        finally { g_list_free(windows); }
    }

    private static nint FindWebView(nint widget)
    {
        if (g_type_check_instance_is_a(widget, webkit_web_view_get_type()) != 0) return widget;
        if (g_type_check_instance_is_a(widget, gtk_container_get_type()) == 0) return 0;
        nint children = gtk_container_get_children(widget);
        try
        {
            foreach (nint child in Children(children))
            {
                nint found = FindWebView(child);
                if (found != 0) return found;
            }
            return 0;
        }
        finally { g_list_free(children); }
    }

    private static IEnumerable<nint> Children(nint list)
    {
        for (nint link = list; link != 0; link = Marshal.ReadIntPtr(link, IntPtr.Size))
            yield return Marshal.ReadIntPtr(link);
    }

    [DllImport("libgtk-3.so.0")] private static extern nint gtk_window_list_toplevels();
    [DllImport("libgtk-3.so.0")] private static extern nint gtk_window_get_title(nint window);
    [DllImport("libgtk-3.so.0")] private static extern nuint gtk_container_get_type();
    [DllImport("libgtk-3.so.0")] private static extern nint gtk_container_get_children(nint container);
    [DllImport("libgobject-2.0.so.0")] private static extern int g_type_check_instance_is_a(nint instance, nuint type);
    [DllImport("libglib-2.0.so.0")] private static extern void g_list_free(nint list);
    [DllImport("libwebkit2gtk-4.1.so.0")] private static extern nuint webkit_web_view_get_type();
    [DllImport("libwebkit2gtk-4.1.so.0")] private static extern void webkit_web_view_terminate_web_process(nint view);
}
