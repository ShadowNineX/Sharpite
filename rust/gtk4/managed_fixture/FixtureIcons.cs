using System.Buffers.Binary;
using System.Diagnostics;
using System.Runtime.InteropServices;
using Sharpite;

namespace Sharpite.Gtk4.ManagedFixture;

internal static class FixtureIcons
{
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void SetGlibProgramName([MarshalAs(UnmanagedType.LPUTF8Str)] string name);

    internal static void SetProgramName(string identity)
    {
        var glib = NativeLibrary.Load("libglib-2.0.so.0");
        try
        {
            var setter = NativeLibrary.GetExport(glib, "g_set_prgname");
            Marshal.GetDelegateForFunctionPointer<SetGlibProgramName>(setter)(identity);
        }
        finally { NativeLibrary.Free(glib); }
    }

    internal static async Task CheckX11Async(SharpiteApp app, Window main, string mainTitle,
        Window peer, string peerTitle, Stream packagedIcon)
    {
        var header = new byte[24];
        await packagedIcon.ReadExactlyAsync(header);
        var width = BinaryPrimitives.ReadInt32BigEndian(header.AsSpan(16));
        var height = BinaryPrimitives.ReadInt32BigEndian(header.AsSpan(20));
        await ExpectX11IconAsync(mainTitle, width, height);
        await ExpectX11IconAsync(peerTitle, width, height);

        var directory = Directory.CreateTempSubdirectory("sharpite-gtk4-icons-");
        var windowPng = Path.Combine(directory.FullName, "window.PNG");
        var appPng = Path.Combine(directory.FullName, "app.png");
        var badPng = Path.Combine(directory.FullName, "bad.png");
        var largePng = Path.Combine(directory.FullName, "large.png");
        try
        {
            // Solid RGBA PNGs with distinct native sizes.
            await File.WriteAllBytesAsync(windowPng, Convert.FromBase64String(
                "iVBORw0KGgoAAAANSUhEUgAAABAAAAAQCAYAAAAf8/9hAAAAGUlEQVR4nGP4z8DwnxLMMGrAqAGjBgwXAwAwxP4QHCfkAAAAAABJRU5ErkJggg=="));
            await File.WriteAllBytesAsync(appPng, Convert.FromBase64String(
                "iVBORw0KGgoAAAANSUhEUgAAACAAAAAgCAYAAABzenr0AAAAKklEQVR4nO3OMQ0AAAACIPuX1hg+jAIkPRMQEBAQEBAQEBAQEBAQEHgHBlfR+GotGw+YAAAAAElFTkSuQmCC"));
            await File.WriteAllBytesAsync(largePng, Convert.FromBase64String(
                "iVBORw0KGgoAAAANSUhEUgAAAgAAAAIAAQMAAADOtka5AAAAA1BMVEUAAP+KeNJXAAAANklEQVR42u3BAQEAAACCIP+vbkhAAQAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAB8G4IAAAFjdVCkAAAAAElFTkSuQmCC"));
            await File.WriteAllTextAsync(badPng, "invalid image");
            if (!await main.SetIconAsync(windowPng) || !await app.SetIconAsync(appPng))
                throw new InvalidOperationException("GTK4 declined a valid X11 icon.");
            await ExpectX11IconAsync(mainTitle, 16, 16);
            await ExpectX11IconAsync(peerTitle, 32, 32);
            if (await main.SetIconAsync(badPng) || await app.SetIconAsync(badPng))
                throw new InvalidOperationException("GTK4 accepted an invalid image.");
            await ExpectX11IconAsync(mainTitle, 16, 16);
            await ExpectX11IconAsync(peerTitle, 32, 32);
            if (!await main.SetIconAsync())
                throw new InvalidOperationException("GTK4 declined to reset the X11 window icon.");
            await ExpectX11IconAsync(mainTitle, 32, 32);
            if (!await app.SetIconAsync())
                throw new InvalidOperationException("GTK4 declined to reset the X11 application icon.");
            await ExpectX11IconAsync(mainTitle, width, height);
            await ExpectX11IconAsync(peerTitle, width, height);
            if (!await main.SetIconAsync(largePng))
                throw new InvalidOperationException("GTK4 declined an oversized but valid X11 PNG.");
            await ExpectX11IconAsync(mainTitle, 240, 240);
            await ExpectX11IconAsync(peerTitle, width, height);
        }
        finally
        {
            File.Delete(windowPng);
            File.Delete(appPng);
            File.Delete(badPng);
            File.Delete(largePng);
            directory.Delete();
        }
        Console.WriteLine("PASS: X11 _NET_WM_ICON showed the packaged default, independent window override, runtime app update, reset and oversized icon fallback.");
    }

    internal static async Task CheckWaylandAsync(SharpiteApp app, Window window)
    {
        var directory = Directory.CreateTempSubdirectory("sharpite-gtk4-wayland-icon-");
        var png = Path.Combine(directory.FullName, "rectangular.png");
        try
        {
            // 16-by-8 RGBA. The compositor must receive a square 16-by-16 buffer.
            await File.WriteAllBytesAsync(png, Convert.FromBase64String(
                "iVBORw0KGgoAAAANSUhEUgAAABAAAAAICAYAAADwdn+XAAAAFUlEQVR4nGP4z8DwnxLMMGrAcDAAAA01/wGXrQmDAAAAAElFTkSuQmCC"));
            if (!await app.SetIconAsync(png) || !await window.SetIconAsync(png) ||
                !await window.SetIconAsync() || !await app.SetIconAsync())
                throw new InvalidOperationException("The compositor unexpectedly declined a supported Wayland icon update.");
        }
        finally
        {
            File.Delete(png);
            directory.Delete();
        }
        Console.WriteLine("PASS: GTK4 accepted app and window icon updates and resets with the Wayland toplevel icon protocol.");
    }

    private static async Task ExpectX11IconAsync(string windowTitle, int width, int height)
    {
        var executable = Environment.GetEnvironmentVariable("SHARPITE_GTK4_XPROP") ?? "/usr/bin/xprop";
        if (!Path.IsPathFullyQualified(executable) || !File.Exists(executable))
            throw new InvalidOperationException("Set SHARPITE_GTK4_XPROP to the absolute path of an existing xprop executable.");
        var start = new ProcessStartInfo(executable)
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        foreach (var argument in new[] { "-name", windowTitle, "_NET_WM_ICON" })
            start.ArgumentList.Add(argument);
        using var process = Process.Start(start) ?? throw new InvalidOperationException("Could not run xprop.");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var readOutput = process.StandardOutput.ReadToEndAsync(timeout.Token);
        var readErrors = process.StandardError.ReadToEndAsync(timeout.Token);
        try { await process.WaitForExitAsync(timeout.Token); }
        catch (OperationCanceledException)
        {
            process.Kill();
            throw;
        }
        var output = await readOutput;
        var errors = await readErrors;
        if (process.ExitCode != 0 || !output.Contains($"Icon ({width} x {height})", StringComparison.Ordinal))
            throw new InvalidOperationException($"X11 icon mismatch for '{windowTitle}' at {width}x{height}: {output.Split('\n')[0]} {errors}");
    }
}
