#Requires -Version 7.3
param([string] $RuntimeIdentifier, [switch] $PublishAot, [switch] $Chromium)

$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
$root = Split-Path $PSScriptRoot -Parent
$probe = Join-Path $root ('artifacts/clipboard-' + [Guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path "$probe/frontend" | Out-Null
$project = "$probe/ClipboardProbe.csproj"
Copy-Item "$root/samples/Sharpite.Demo/Sharpite.Demo.csproj" $project
Set-Content "$probe/Program.cs" @'
using System.Runtime.InteropServices;
using Sharpite;

if (!args.Contains("--disposable-clipboard"))
    throw new ArgumentException("Run this fixture only where it can replace the clipboard.");
const string runtimeArgument = "--expect-rid=";
var expectedRuntime = args.FirstOrDefault(value => value.StartsWith(runtimeArgument, StringComparison.Ordinal))?[runtimeArgument.Length..];
if (expectedRuntime is not null && RuntimeInformation.RuntimeIdentifier != expectedRuntime)
    throw new PlatformNotSupportedException($"Expected {expectedRuntime}, got {RuntimeInformation.RuntimeIdentifier}.");
var builder = SharpiteApp.CreateBuilder(args).Identity("org.sharpite.clipboard-probe", "Clipboard probe")
    .MainWindow(window => window.AllowDesktop(DesktopAccess.ClipboardRead | DesktopAccess.ClipboardWrite)
        .AllowClipboardHtml().AllowSensitiveClipboardText().AllowClipboardImageRead().AllowClipboardImageWrite());
if (args.Contains("--chromium")) builder.UseBackend(WebViewBackend.Chromium);
using var app = builder.Build();
Check.App = app;
app.Run();
Environment.ExitCode = Check.Result;

/// <summary>Checks native clipboard formats and reports the result from the live frontend.</summary>
public static partial class Check
{
    internal static SharpiteApp App = null!;
    internal static int Result = 1;

    /// <summary>Reads the expected platform-specific format from the live clipboard.</summary>
    [JsFunction] public static Task<bool> HasFormat(bool sensitive, bool image = false)
    {
        var result = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        App.Dispatch(() =>
        {
            try { result.SetResult(HasNativeFormat(sensitive, image)); }
            catch (Exception exception) { result.SetException(exception); }
        });
        return result.Task;
    }

    private static bool HasNativeFormat(bool sensitive, bool image)
    {
        if (OperatingSystem.IsWindows())
        {
            if (image) return IsClipboardFormatAvailable(17); // CF_DIBV5
            var name = sensitive ? "ExcludeClipboardContentFromMonitorProcessing" : "HTML Format";
            return IsClipboardFormatAvailable(RegisterClipboardFormat(name));
        }
        if (OperatingSystem.IsLinux())
        {
            var selection = image ? "image/png" : sensitive ? "x-kde-passwordManagerHint" : "text/html";
            var clipboard = GtkClipboardGet(GdkAtomIntern("CLIPBOARD", 0));
            var data = GtkClipboardWait(clipboard, GdkAtomIntern(selection, 0));
            if (data == 0) return false;
            try
            {
                int length = GtkSelectionLength(data);
                if (length < 0) return false;
                if (image) return length > 8 && Marshal.ReadByte(GtkSelectionBytes(data)) == 137;
                var value = Marshal.PtrToStringUTF8(GtkSelectionBytes(data), length);
                return value == (sensitive ? "secret" : "<b>Δ🌱</b>");
            }
            finally { GtkSelectionFree(data); }
        }
        if (OperatingSystem.IsMacOS())
        {
            var name = image ? "public.png" : sensitive ? "org.nspasteboard.ConcealedType" : "public.html";
            var pasteboard = ObjcSend(ObjcClass("NSPasteboard"), ObjcSelector("generalPasteboard"));
            var type = ObjcSendString(ObjcClass("NSString"), ObjcSelector("stringWithUTF8String:"), name);
            return ObjcSendPointer(pasteboard, ObjcSelector("dataForType:"), type) != 0;
        }
        throw new PlatformNotSupportedException();
    }

    /// <summary>Records the check result and closes the fixture.</summary>
    [JsFunction] public static void Finish(string? error)
    {
        Result = error is null ? 0 : 1;
        Console.WriteLine(error ?? "PASS: clipboard HTML, text fallback, sensitive format and RGBA image");
        App.Quit();
    }

    [LibraryImport("user32", EntryPoint = "RegisterClipboardFormatW", StringMarshalling = StringMarshalling.Utf16)]
    private static partial uint RegisterClipboardFormat(string name);
    [LibraryImport("user32")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool IsClipboardFormatAvailable(uint format);
    [LibraryImport("libgdk-3.so.0", EntryPoint = "gdk_atom_intern", StringMarshalling = StringMarshalling.Utf8)]
    private static partial nint GdkAtomIntern(string name, int onlyIfExists);
    [LibraryImport("libgtk-3.so.0", EntryPoint = "gtk_clipboard_get")]
    private static partial nint GtkClipboardGet(nint atom);
    [LibraryImport("libgtk-3.so.0", EntryPoint = "gtk_clipboard_wait_for_contents")]
    private static partial nint GtkClipboardWait(nint clipboard, nint atom);
    [LibraryImport("libgtk-3.so.0", EntryPoint = "gtk_selection_data_get_data")]
    private static partial nint GtkSelectionBytes(nint data);
    [LibraryImport("libgtk-3.so.0", EntryPoint = "gtk_selection_data_get_length")]
    private static partial int GtkSelectionLength(nint data);
    [LibraryImport("libgtk-3.so.0", EntryPoint = "gtk_selection_data_free")]
    private static partial void GtkSelectionFree(nint data);
    [LibraryImport("/usr/lib/libobjc.A.dylib", EntryPoint = "objc_getClass", StringMarshalling = StringMarshalling.Utf8)]
    private static partial nint ObjcClass(string name);
    [LibraryImport("/usr/lib/libobjc.A.dylib", EntryPoint = "sel_registerName", StringMarshalling = StringMarshalling.Utf8)]
    private static partial nint ObjcSelector(string name);
    [LibraryImport("/usr/lib/libobjc.A.dylib", EntryPoint = "objc_msgSend")]
    private static partial nint ObjcSend(nint target, nint selector);
    [LibraryImport("/usr/lib/libobjc.A.dylib", EntryPoint = "objc_msgSend")]
    private static partial nint ObjcSendPointer(nint target, nint selector, nint value);
    [LibraryImport("/usr/lib/libobjc.A.dylib", EntryPoint = "objc_msgSend", StringMarshalling = StringMarshalling.Utf8)]
    private static partial nint ObjcSendString(nint target, nint selector, string value);
}
'@
Set-Content "$probe/frontend/index.html" @'
<!doctype html><meta charset="utf-8"><title>Sharpite clipboard probe</title>
<script type="module">
import { desktop, finish, hasFormat } from './sharpite/bindings.js';
const clipboard = desktop.clipboard;
function check(condition, message) { if (!condition) throw new Error(message); }
const markup = '<b>Δ🌱</b>';
let stage = 'HTML with explicit fallback';
try {
    await clipboard.writeHtml(markup, 'Δ🌱');
    check(await clipboard.readText() === 'Δ🌱', 'HTML plain-text fallback did not round-trip.');
    check(await hasFormat(false), 'The native rich clipboard format is missing.');
    stage = 'HTML with implicit fallback';
    await clipboard.writeHtml(markup);
    check(await clipboard.readText() === markup, 'The omitted fallback did not use the fragment source.');
    stage = 'sensitive text';
    await clipboard.writeSensitiveText('Disposable sample Δ🌱');
    check(await clipboard.readText() === 'Disposable sample Δ🌱', 'Sensitive text could not be pasted.');
    check(await hasFormat(true), 'The sensitive content marker is missing.');
    check(!await hasFormat(false), 'Sensitive text retained an old HTML representation.');
    stage = 'plain text';
    await clipboard.writeText('ordinary text');
    check(await clipboard.readText() === 'ordinary text', 'Plain text did not round-trip.');
    check(!await hasFormat(true), 'An ordinary write retained the sensitive marker.');
    stage = 'empty clipboard';
    await clipboard.clear();
    check(await clipboard.readText() === null, 'Plain text is still available after clear.');
    check(await clipboard.readImage() === null, 'An empty clipboard returned an image.');
    stage = 'small RGBA image';
    await verifyImage(3, 2, new Uint8Array([
        255, 0, 0, 255, 0, 255, 0, 128, 0, 0, 255, 255,
        255, 255, 0, 255, 9, 128, 80, 255, 55, 55, 55, 255,
    ]));
    const large = new Uint8Array(3840 * 2160 * 4);
    for (let i = 0; i < large.length; i += 4) {
        large[i] = (i / 4) & 255;
        large[i + 1] = (i >>> 13) & 255;
        large[i + 2] = 65;
        large[i + 3] = 255;
    }
    stage = '4K RGBA image';
    await verifyImage(3840, 2160, large);
    stage = 'image clear';
    await clipboard.clear();
    check(await clipboard.readImage() === null, 'An image was still available after clear.');
    await finish(null);
} catch (error) { await finish(`${stage}: ${String(error)}`); }

async function verifyImage(width, height, rgba) {
    await clipboard.writeImage(width, height, rgba);
    check(await hasFormat(false, true), 'The native image clipboard format is missing.');
    check(await clipboard.readText() === null, 'The image retained an old text representation.');
    const image = await clipboard.readImage();
    check(image?.width === width && image.height === height, 'The clipboard image has unexpected dimensions.');
    const pixels = new Uint8Array(image.rgba);
    check(pixels.length === rgba.length && pixels.every((value, i) => value === rgba[i]), 'Clipboard pixels changed.');
}
</script>
'@

$publish = @('-c', 'Release', '--self-contained', '-p:AllowUnsafeBlocks=true', '-p:NuGetAudit=false',
    '-p:UseSharedCompilation=false', '-m:1', '-v:q', '-o', "$probe/published")
if ($RuntimeIdentifier) { $publish += @('-r', $RuntimeIdentifier) }
if ($PublishAot) { $publish += '-p:PublishAot=true' }
if ($Chromium) { $publish += '-p:SharpiteBundleChromium=true' }
dotnet publish $project @publish
$suffix = if ($RuntimeIdentifier -like 'win-*' -or (!$RuntimeIdentifier -and $IsWindows)) { '.exe' } else { '' }
Write-Output "$probe/published/ClipboardProbe$suffix"
