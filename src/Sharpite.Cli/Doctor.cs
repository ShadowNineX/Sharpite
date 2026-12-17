using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;
using Microsoft.Win32;

namespace Sharpite.Cli;

/// <summary>Checks the active toolchain and desktop runtime without starting the app.</summary>
internal sealed class Doctor(string? project, ProcessRunner processes)
{
    private readonly string _root = project is null ? Environment.CurrentDirectory : Path.GetDirectoryName(project)!;
    private bool _failed;

    internal async Task<int> RunAsync(CancellationToken token)
    {
        Console.WriteLine($"Sharpite on {RuntimeInformation.RuntimeIdentifier}, .NET {Environment.Version}");
        await CheckSdkAsync(token);
        CheckWebView();
        if (project is null)
            Console.WriteLine("No project selected. Use 'sharpite doctor --project <path>' to check the frontend.");
        else
            await CheckFrontendAsync(project, token);
        return _failed ? 1 : 0;
    }

    private void Check(bool success, string name, string fix)
    {
        if (success) Console.WriteLine($"[ok] {name}");
        else
        {
            _failed = true;
            Console.WriteLine($"[fail] {name}. {fix}");
        }
    }

    private async Task CheckSdkAsync(CancellationToken token)
    {
        var sdkList = await ProbeAsync("dotnet", ["--list-sdks"], token);
        var sdks = (sdkList ?? "").Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(line => line.Split(' ')[0]).Where(IsVersion).ToArray();
        Check(sdks.Any(sdk => sdk.StartsWith("11.", StringComparison.Ordinal)),
            $"Installed SDKs: {(sdks.Length == 0 ? "none detected" : string.Join(", ", sdks))}",
            "Install the .NET 11 SDK and make sure dotnet is on PATH.");
        var sdk = await ProbeVersionAsync("dotnet", token);
        Check(sdk?.Major >= 11, $"Selected SDK: {sdk?.ToString() ?? "unavailable"}",
            "Run 'dotnet --version' in the project directory and check global.json for an incompatible SDK pin.");
    }

    private void CheckWebView()
    {
        if (OperatingSystem.IsWindows())
        {
            // Microsoft documents the machine-wide install in the 32-bit view and the user install in HKCU.
            const string client = @"SOFTWARE\Microsoft\EdgeUpdate\Clients\{F3017226-FE2A-4295-8BDF-00C3A9A7E4C5}";
            Version? runtime = null;
            foreach (var hive in new[] { RegistryHive.LocalMachine, RegistryHive.CurrentUser })
            {
                var view = hive == RegistryHive.LocalMachine ? RegistryView.Registry32 : RegistryView.Default;
                try
                {
                    using var key = RegistryKey.OpenBaseKey(hive, view);
                    using var install = key.OpenSubKey(client);
                    if (Version.TryParse(install?.GetValue("pv") as string, out var version) && version > new Version(0, 0, 0, 0))
                    {
                        runtime = version;
                        break;
                    }
                }
                catch (UnauthorizedAccessException) { Console.WriteLine($"[warn] Cannot read the {hive} WebView2 version."); }
            }
            Check(runtime is not null, $"WebView2 Evergreen {runtime}".TrimEnd(),
                "Install or repair the Microsoft Edge WebView2 Evergreen Runtime.");
        }
        else if (OperatingSystem.IsLinux())
        {
            Check(HasExport("libgtk-3.so.0", "gtk_init_check"), "GTK 3",
                "Install GTK 3 (libgtk-3-0t64 on Ubuntu 24.04).");
            Check(HasExport("libwebkit2gtk-4.1.so.0", "webkit_web_view_new"), "WebKitGTK 4.1",
                "Install the WebKitGTK 4.1 runtime (libwebkit2gtk-4.1-0 on Ubuntu).");
            if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable("DISPLAY")) &&
                string.IsNullOrEmpty(Environment.GetEnvironmentVariable("WAYLAND_DISPLAY")))
                Console.WriteLine("[warn] No display detected. Run the app in a graphical session or use xvfb-run for CI.");
        }
        else if (OperatingSystem.IsMacOS())
        {
            Check(HasExport("/System/Library/Frameworks/WebKit.framework/WebKit", "OBJC_CLASS_$_WKWebView"),
                "WKWebView", "Check the system WebKit framework and update macOS.");
        }
        else Check(false, "Unsupported platform", "Run on Windows, Linux or macOS.");
    }

    private async Task CheckFrontendAsync(string path, CancellationToken token)
    {
        var properties = await ProbeAsync("dotnet", ["msbuild", path, "-nologo",
            "-getProperty:SharpiteFrontend,SharpiteFrontendDirectory"], token);
        string? mode = null, folder = null;
        if (properties is not null)
        {
            using var json = JsonDocument.Parse(properties);
            var settings = json.RootElement.GetProperty("Properties");
            mode = settings.GetProperty("SharpiteFrontend").GetString();
            folder = settings.GetProperty("SharpiteFrontendDirectory").GetString();
        }
        var known = mode is "Html" or "Razor" or "Vite";
        Check(known, $"{Path.GetFileName(path)} frontend: {(known ? mode : "unknown")}",
            "Run 'dotnet restore', check the Sharpite reference and set SharpiteFrontend to Html, Razor or Vite.");
        var frontend = FrontendDirectory.Resolve(_root, folder);
        var name = Path.GetRelativePath(_root, frontend).Replace('\\', '/');
        Check(File.Exists(Path.Combine(frontend, "index.html")), $"{name}/index.html",
            $"Add the entry page under {name}/ in the project directory.");
        if (mode != "Vite") return;

        var node = await ProbeVersionAsync("node", token);
        Check(node is { Major: 20, Minor: >= 19 } || node >= new Version(22, 12),
            $"Node.js: {node?.ToString() ?? "unavailable"}", "Install Node.js 24 or another version supported by Vite and check PATH.");
        var bun = await ProbeVersionAsync("bun", token);
        Check(bun is not null, $"Bun: {bun?.ToString() ?? "unavailable"}", "Install Bun and check PATH.");
        Check(File.Exists(Path.Combine(frontend, "package.json")), $"{name}/package.json",
            "Restore the Vite project's package manifest.");
        foreach (var file in new[] { "vite/bin/vite.js", "@sharpite/vite/dist/dev.js", "@sharpite/vite/dist/index.js" })
            Check(File.Exists(Path.Combine(frontend, "node_modules", file)), file,
                $"Run 'bun install --cwd {(name.Contains(' ') ? $"\"{name}\"" : name)}' from the app directory.");
    }

    private static bool HasExport(string library, string symbol)
    {
        if (!NativeLibrary.TryLoad(library, out var handle)) return false;
        try { return NativeLibrary.TryGetExport(handle, symbol, out _); }
        finally { NativeLibrary.Free(handle); }
    }

    private static bool IsVersion(string value) => Version.TryParse(value.Split('-')[0], out _);

    private async Task<Version?> ProbeVersionAsync(string tool, CancellationToken token)
    {
        var output = await ProbeAsync(tool, ["--version"], token);
        return Version.TryParse(output?.TrimStart('v').Split('-')[0], out var version) ? version : null;
    }

    private async Task<string?> ProbeAsync(string tool, string[] arguments, CancellationToken token)
    {
        var executable = processes.FindTool(tool);
        if (executable is null) return null;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(15));
        var info = new ProcessStartInfo(executable, arguments)
        {
            WorkingDirectory = _root,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            InheritedHandles = []
        };
        info.Environment["DOTNET_CLI_USE_MSBUILD_SERVER"] = "0";
        info.Environment["DOTNET_NOLOGO"] = "1";
        try
        {
            var result = await Process.RunAndCaptureTextAsync(info, timeout.Token);
            token.ThrowIfCancellationRequested();
            return result.ExitStatus is { ExitCode: 0, Canceled: false } ? result.StandardOutput.Trim() : null;
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            Console.WriteLine($"[warn] {tool} timed out after 15 seconds.");
            return null;
        }
        catch (Win32Exception) { return null; }
    }
}
