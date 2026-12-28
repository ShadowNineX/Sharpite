#!/bin/sh
# Run inside an isolated X11 or Wayland session with the Linux adapter built.
set -eu
test "${SHARPITE_TEST_PRIVATE_DISPLAY:-}" = 1 || {
    printf '%s\n' 'The print probe requires a private graphical session.' >&2
    exit 1
}
root=$(CDPATH= cd -- "$(dirname -- "$0")/.." && pwd)
mkdir -p "$root/artifacts"
probe=$(mktemp -d "$root/artifacts/linux-print.XXXXXXXX")
mkdir -p "$probe/frontend" "$probe/config/gtk-3.0" "$probe/data" "$probe/cache"
cp "$root/samples/Sharpite.Demo/Sharpite.Demo.csproj" "$probe/PrintProbe.csproj"
printf '%s\n' '[Settings]' 'gtk-print-backends=file' >"$probe/config/gtk-3.0/settings.ini"

cat >"$probe/frontend/index.html" <<'HTML'
<!doctype html><meta charset="utf-8"><title>WebKitGTK print fixture</title>
<style>body { font: 20px monospace; }</style>
<p>SHARPITEPRINTFIXTURE9</p><script type="module" src="./print.js"></script>
HTML
cat >"$probe/frontend/print.js" <<'JS'
import { desktop, failed, peerDenied, waitForPeer, waitForCancel, waitForFile } from '/sharpite/bindings.js';
try {
    if (location.search === '?peer') {
        const denied = await desktop.webView.print().then(() => false, error => error.message === 'forbidden');
        if (!denied) throw new Error('The peer printed without the WebView grant.');
        await peerDenied();
    } else {
        await waitForPeer();
        await desktop.webView.print();
        await waitForCancel();
        await desktop.webView.print();
        await waitForFile();
    }
} catch (error) {
    await failed(String(error?.stack ?? error));
}
JS

cat >"$probe/Program.cs" <<'CS'
using System.Runtime.InteropServices;
using Sharpite;
using Sharpite.Samples;

Probe.Target = Path.GetFullPath(args[0]);
using var app = SharpiteApp.CreateBuilder()
    .Identity("org.sharpite.probe.print." + Guid.NewGuid().ToString("N"), "WebKitGTK print fixture")
    .CaptureFrontendErrors()
    .MainWindow(w => w.Title(Probe.OwnerTitle).AllowDesktop(DesktopAccess.WebView))
    .Window("peer", w => w.Title("Unprivileged print peer").Navigate("/?peer"))
    .Build();
Environment.ExitCode = 1;
using var smoke = new SmokeTest(TimeProvider.System, 45, error =>
{
    if (error is null)
    {
        Console.WriteLine("PASS: WebKitGTK print dialog ownership, cancellation, local grant and file submission");
        Environment.ExitCode = 0;
    }
    else Console.Error.WriteLine(error);
    app.Quit();
});
Probe.Smoke = smoke;
app.Error += error => smoke.Fail($"{error.Source}: {error.Message}");
Probe.WatchDialogs();
smoke.Begin("print permission, cancel and PDF");
app.Run();

/// <summary>Drives the native GTK file printer within an isolated session.</summary>
public static partial class Probe
{
    internal const string OwnerTitle = "Sharpite WebKitGTK print owner";
    internal static string Target = null!;
    internal static SmokeTest Smoke = null!;
    private static readonly TaskCompletionSource peer = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private static readonly TaskCompletionSource cancelled = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private static readonly TaskCompletionSource submitted = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private const int Ok = -5, Cancel = -6;
    private static bool cancelSent, configured;

    /// <summary>Records the print request denied in the ungranted peer.</summary>
    [JsFunction] public static void PeerDenied() => peer.TrySetResult();

    /// <summary>Waits for the separate peer permission check.</summary>
    [JsFunction] public static Task WaitForPeer() => peer.Task.WaitAsync(TimeSpan.FromSeconds(15));

    /// <summary>Checks that cancelling the native dialog produced no file.</summary>
    [JsFunction]
    public static async Task WaitForCancel()
    {
        await cancelled.Task.WaitAsync(TimeSpan.FromSeconds(10));
        if (File.Exists(Target)) throw new InvalidOperationException("Cancel produced a PDF.");
    }

    /// <summary>Waits for the virtual printer to write the PDF trailer.</summary>
    [JsFunction]
    public static async Task WaitForFile()
    {
        await submitted.Task.WaitAsync(TimeSpan.FromSeconds(10));
        for (int attempt = 0; attempt < 120; ++attempt)
        {
            if (File.Exists(Target))
            {
                var bytes = await File.ReadAllBytesAsync(Target);
                if (bytes.AsSpan().StartsWith("%PDF-"u8) &&
                    bytes.AsSpan().LastIndexOf("%%EOF"u8) >= 0)
                {
                    Smoke.Pass();
                    return;
                }
            }
            await Task.Delay(50);
        }
        throw new TimeoutException("GTK did not finish writing a PDF.");
    }

    /// <summary>Reports a frontend test failure.</summary>
    [JsFunction] public static void Failed(string message) => Smoke.Fail(message);

    internal static unsafe void WatchDialogs() => g_timeout_add(50, &InspectDialog, 0);

    [UnmanagedCallersOnly(CallConvs = [typeof(System.Runtime.CompilerServices.CallConvCdecl)])]
    private static int InspectDialog(nint _)
    {
        nint dialog = FindDialog();
        if (dialog == 0) return 1;
        try
        {
            nint owner = gtk_window_get_transient_for(dialog);
            if (owner == 0 || Marshal.PtrToStringUTF8(gtk_window_get_title(owner)) != OwnerTitle)
                throw new InvalidOperationException("Native print dialog has the wrong owner.");
            if (!cancelSent)
            {
                cancelSent = true;
                gtk_dialog_response(dialog, Cancel);
                cancelled.TrySetResult();
                return 1;
            }

            var uri = new Uri(Target).AbsoluteUri;
            if (!configured)
            {
                nint settings = gtk_print_settings_new();
                try
                {
                    gtk_print_settings_set(settings, "printer", "Print to File");
                    gtk_print_settings_set(settings, "output-file-format", "pdf");
                    gtk_print_settings_set(settings, "output-uri", uri);
                    gtk_print_unix_dialog_set_settings(dialog, settings);
                }
                finally { g_object_unref(settings); }
                configured = true;
                return 1;
            }

            nint printer = gtk_print_unix_dialog_get_selected_printer(dialog);
            if (printer == 0) return 1;
            if (gtk_printer_is_virtual(printer) == 0)
                throw new InvalidOperationException("The selected printer is not virtual.");
            nint selected = gtk_print_unix_dialog_get_settings(dialog);
            try
            {
                if (Marshal.PtrToStringUTF8(gtk_print_settings_get(selected, "output-uri")) != uri)
                    throw new InvalidOperationException("The selected PDF path is outside the fixture.");
            }
            finally { g_object_unref(selected); }
            gtk_dialog_response(dialog, Ok);
            submitted.TrySetResult();
        }
        catch (Exception error)
        {
            gtk_dialog_response(dialog, Cancel);
            Smoke.Fail(error.Message);
        }
        return 0;
    }

    private static nint FindDialog()
    {
        nint list = gtk_window_list_toplevels();
        try
        {
            nuint type = gtk_print_unix_dialog_get_type();
            for (nint item = list; item != 0; item = Marshal.ReadIntPtr(item, IntPtr.Size))
            {
                nint widget = Marshal.ReadIntPtr(item);
                if (g_type_check_instance_is_a(widget, type) != 0 && gtk_widget_get_visible(widget) != 0)
                    return widget;
            }
            return 0;
        }
        finally { g_list_free(list); }
    }

    private const string Gtk = "libgtk-3.so.0", Glib = "libglib-2.0.so.0", GObject = "libgobject-2.0.so.0";
    [LibraryImport(Gtk)] private static partial nint gtk_window_list_toplevels();
    [LibraryImport(Gtk)] private static partial nint gtk_window_get_transient_for(nint window);
    [LibraryImport(Gtk)] private static partial nint gtk_window_get_title(nint window);
    [LibraryImport(Gtk)] private static partial nuint gtk_print_unix_dialog_get_type();
    [LibraryImport(Gtk)] private static partial nint gtk_print_settings_new();
    [LibraryImport(Gtk, StringMarshalling = StringMarshalling.Utf8)]
    private static partial void gtk_print_settings_set(nint settings, string key, string value);
    [LibraryImport(Gtk, StringMarshalling = StringMarshalling.Utf8)]
    private static partial nint gtk_print_settings_get(nint settings, string key);
    [LibraryImport(Gtk)] private static partial void gtk_print_unix_dialog_set_settings(nint dialog, nint settings);
    [LibraryImport(Gtk)] private static partial nint gtk_print_unix_dialog_get_settings(nint dialog);
    [LibraryImport(Gtk)] private static partial nint gtk_print_unix_dialog_get_selected_printer(nint dialog);
    [LibraryImport(Gtk)] private static partial int gtk_printer_is_virtual(nint printer);
    [LibraryImport(Gtk)] private static partial int gtk_widget_get_visible(nint widget);
    [LibraryImport(Gtk)] private static partial void gtk_dialog_response(nint dialog, int response);
    [LibraryImport(Glib)] private static partial void g_list_free(nint list);
    [LibraryImport(Glib)]
    private static unsafe partial uint g_timeout_add(uint milliseconds, delegate* unmanaged[Cdecl]<nint, int> callback, nint state);
    [LibraryImport(GObject)] private static partial int g_type_check_instance_is_a(nint instance, nuint type);
    [LibraryImport(GObject)] private static partial void g_object_unref(nint instance);
}
CS

dotnet build "$probe/PrintProbe.csproj" -c Release -m:1 -p:UseSharedCompilation=false -p:AllowUnsafeBlocks=true -v:q
GTK_PRINT_BACKENDS=file GTK_USE_PORTAL=0 LC_ALL=C.UTF-8 \
    DBUS_SYSTEM_BUS_ADDRESS="unix:path=$probe/no-system-bus" CUPS_SERVER="$probe/no-cups-socket" \
    XDG_CONFIG_HOME="$probe/config" XDG_DATA_HOME="$probe/data" XDG_CACHE_HOME="$probe/cache" \
    timeout -k 5s 65s "$probe/bin/Release/net11.0/PrintProbe" "$probe/page.pdf"

python3 - "$probe/page.pdf" <<'PY'
import pathlib
import re
import sys
import zlib

pdf = pathlib.Path(sys.argv[1]).read_bytes()
assert pdf.startswith(b"%PDF-") and pdf.rstrip().endswith(b"%%EOF"), "incomplete PDF"
assert len(re.findall(rb"/Type\s*/Page\b", pdf)) == 1, "expected one printed page"
streams = []
for stream in re.findall(rb"(?<![A-Za-z])stream\r?\n(.*?)\r?\nendstream", pdf, re.S):
    try:
        stream = zlib.decompress(stream)
    except zlib.error:
        pass
    streams.append(stream)

# Cairo can represent the fixture's single font with hex glyph IDs and a
# ToUnicode map instead of writing the page text as PDF literal strings.
glyphs = {}
for stream in streams:
    for chars in re.findall(rb"beginbfchar(.*?)endbfchar", stream, re.S):
        for glyph, code in re.findall(rb"<([\dA-Fa-f]+)>\s*<([\dA-Fa-f]+)>", chars):
            glyphs[bytes.fromhex(glyph.decode())] = bytes.fromhex(code.decode()).decode("utf-16-be")
    for ranges in re.findall(rb"beginbfrange(.*?)endbfrange", stream, re.S):
        for first, last, start in re.findall(rb"<([\dA-Fa-f]+)>\s*<([\dA-Fa-f]+)>\s*<([\dA-Fa-f]+)>", ranges):
            width = len(first) // 2
            for offset, code in enumerate(range(int(first, 16), int(last, 16) + 1)):
                glyphs[code.to_bytes(width, "big")] = chr(int(start, 16) + offset)

text = []
widths = {len(glyph) for glyph in glyphs}
for stream in streams:
    for drawing in re.findall(rb"(?m)^BT\s(.*?)^ET\b", stream, re.S):
        text.extend(value.decode("ascii", "ignore") for value in re.findall(rb"\(([^()]*)\)", drawing))
        if len(widths) == 1:
            width = next(iter(widths))
            for values in re.findall(rb"<([\dA-Fa-f]+)>", drawing):
                codes = bytes.fromhex(values.decode())
                text.extend(glyphs.get(codes[i : i + width], "") for i in range(0, len(codes), width))
if "SHARPITEPRINTFIXTURE9" not in "".join(text):
    raise SystemExit("PDF does not contain the expected WebKit page text")
print("PASS: native file printer emitted a complete PDF with the WebKit page text")
PY
printf 'Print fixture: %s\n' "$probe"
