using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Threading.Channels;

namespace Sharpite.Cli;

internal static class Program
{
    private const string Help = """
        Sharpite desktop development

          sharpite dev [--project <path>] [-- <app arguments>]
              Start the same Debug session as dotnet run. Press Ctrl+C to stop.
          sharpite bindings [--project <path>]
              Refresh generated clients and IntelliSense without launching the app.
          sharpite doctor
              Show the platform, system webview requirements and installed .NET SDKs.

        Create an app with dotnet new sharpite -n MyApp --frontend html
        Choose html, vite or razor. Vite apps need bun install --cwd frontend once.
        """;

    internal static async Task<int> Main(string[] args)
    {
        using var stop = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) => { e.Cancel = true; stop.Cancel(); };
        try
        {
            switch (args)
            {
                case [] or ["--help"] or ["-h"] or ["help"] or ["dev" or "bindings" or "doctor", "--help" or "-h"]:
                    Console.WriteLine(Help);
                    return 0;
                case ["assets", .. var options]:
                    await Packaging.CreateAsync(options, stop.Token);
                    return 0;
                case ["dev", .. var run]:
                    // Let MSBuild select the runner version from the app's package.
                    return await RunAsync(new("dotnet", ["run", .. run]), stop.Token);
                case ["bindings"]:
                case ["bindings", "--project", _]:
                    var projectPath = args.Length == 3 ? Path.GetFullPath(args[2]) : Environment.CurrentDirectory;
                    return await RunAsync(new("dotnet", ["build", projectPath, "-t:SharpiteBindings",
                        "-p:SharpiteBindingsOnly=true", "--nologo"]), stop.Token);
                case ["session", var project, var mode, var generated, var entry, var config, var framework, var rid, .. var pass]
                    when rid.StartsWith("rid=", StringComparison.Ordinal):
                    return await SessionAsync(project, mode, generated, entry, config, framework, rid[4..], pass, stop.Token);
                case ["doctor"]:
                    Console.WriteLine($"Sharpite on {RuntimeInformation.RuntimeIdentifier}, .NET {Environment.Version}");
                    Console.WriteLine(OperatingSystem.IsWindows() ? "Requires WebView2 Evergreen." :
                        OperatingSystem.IsMacOS() ? "Requires WKWebView." : "Requires GTK 3 and WebKitGTK 4.1.");
                    Console.WriteLine("Installed SDKs (Sharpite targets .NET 11)");
                    return await RunAsync(new("dotnet", ["--list-sdks"]), stop.Token);
                default:
                    Console.Error.WriteLine("Unknown command or invalid arguments. Run sharpite --help for usage.");
                    return 2;
            }
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { return 130; }
        catch (Exception ex) { Console.Error.WriteLine($"Sharpite: {ex.Message}"); return 1; }
    }

    private static Process Start(ProcessStartInfo info)
    {
        info.UseShellExecute = false;
        if (OperatingSystem.IsWindows() || OperatingSystem.IsLinux()) info.KillOnParentExit = true;
        return Process.Start(info) ?? throw new InvalidOperationException($"Could not start {info.FileName}.");
    }

    internal static async Task<int> RunAsync(ProcessStartInfo info, CancellationToken token)
    {
        using var child = Start(info);
        await child.SafeHandle.WaitForExitOrKillOnCancellationAsync(token);
        return child.ExitCode;
    }

    private static async Task<int> SessionAsync(string project, string mode, string generated, string entry,
        string configuration, string framework, string runtime, string[] args, CancellationToken token)
    {
        var root = Path.GetDirectoryName(project)!;
        var frontend = Path.Combine(root, "frontend");
        Process? vite = null;
        try
        {
            string? server = null;
            if (mode == "Vite")
            {
                if (!File.Exists(Path.Combine(frontend, "node_modules", "@sharpite", "vite", "dist", "dev.js")))
                    throw new FileNotFoundException("Missing @sharpite/vite. Run 'bun install --cwd frontend' from the app directory.");
                var nonce = Convert.ToHexString(RandomNumberGenerator.GetBytes(24));
                var info = new ProcessStartInfo("node", ["node_modules/@sharpite/vite/dist/dev.js"])
                {
                    WorkingDirectory = frontend,
                    RedirectStandardOutput = true
                };
                info.Environment["SHARPITE_DEV_TOKEN"] = nonce;
                info.Environment["SHARPITE_BINDINGS"] = generated;
                vite = Start(info);
                using var ready = CancellationTokenSource.CreateLinkedTokenSource(token);
                ready.CancelAfter(TimeSpan.FromSeconds(30));
                string? line;
                try { line = await vite.StandardOutput.ReadLineAsync(ready.Token); }
                catch (OperationCanceledException) when (!token.IsCancellationRequested)
                {
                    throw new TimeoutException("Vite did not start within 30 seconds. Check frontend/vite.config.ts and the Vite log above.");
                }
                if (line?.Split(' ') is not ["SHARPITE_READY", var url, var echo] || echo != nonce ||
                    !Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme != "http" || uri.Host != "127.0.0.1")
                    throw new InvalidOperationException("Vite startup failed. Check frontend/vite.config.ts and run 'bun install --cwd frontend'.");
                server = url;
                _ = vite.StandardOutput.BaseStream.CopyToAsync(Stream.Null, token);
            }

            var changes = Channel.CreateBounded<string>(1);
            using var watcher = new FileSystemWatcher(root) { IncludeSubdirectories = true };
            void Changed(object sender, FileSystemEventArgs e)
            {
                if (IsSource(e.Name)) changes.Writer.TryWrite(e.Name!);
                else if (e is RenamedEventArgs renamed && IsSource(renamed.OldName))
                    changes.Writer.TryWrite(renamed.OldName!);
            }
            watcher.Changed += Changed;
            watcher.Renamed += Changed;
            watcher.Created += Changed;
            watcher.Deleted += Changed;
            watcher.EnableRaisingEvents = true;
            Console.WriteLine($"Sharpite dev · {mode} · {Path.GetFileNameWithoutExtension(project)}");
            Console.WriteLine(server is null ? "Watching frontend/ for page reloads." : $"Vite HMR at {server}");
            Console.WriteLine("C# and Razor edits restart the app. Press Ctrl+C to stop.");
            var lost = vite?.WaitForExitAsync(token) ?? Task.Delay(Timeout.Infinite, token);
            while (!token.IsCancellationRequested)
            {
                using var iteration = CancellationTokenSource.CreateLinkedTokenSource(token);
                var app = OperatingSystem.IsWindows() && entry.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)
                    ? new ProcessStartInfo(entry, args)
                    : new ProcessStartInfo("dotnet", [entry, .. args]);
                app.WorkingDirectory = root;
                app.Environment["SHARPITE_DEV_ROOT"] = frontend;
                app.Environment["SHARPITE_DEV_URL"] = server;
                var run = RunAsync(app, iteration.Token);
                var changed = changes.Reader.ReadAsync(iteration.Token).AsTask();
                var first = await Task.WhenAny(run, changed, lost);
                iteration.Cancel();
                if (first == run) return await run;
                try { await run; } catch (OperationCanceledException) { }
                token.ThrowIfCancellationRequested();
                if (first == lost) throw new InvalidOperationException("Vite stopped. Closing the development session.");
                var change = await changed;
                do
                {
                    Console.WriteLine($"Rebuilding after {change} changed...");
                    await Task.Delay(240, token);
                    while (changes.Reader.TryRead(out _)) { }
                    var build = new ProcessStartInfo("dotnet", ["build", project, "-c", configuration,
                        "-f", framework, "--nologo", "-v:q", "-p:SharpiteDevBuild=true"])
                    {
                        WorkingDirectory = root
                    };
                    if (runtime.Length > 0)
                    {
                        build.ArgumentList.Add("-r");
                        build.ArgumentList.Add(runtime);
                    }
                    if (await RunAsync(build, token) == 0) break;
                    Console.Error.WriteLine("Build failed. Edit a source file to retry.");
                    var retry = changes.Reader.ReadAsync(token).AsTask();
                    if (await Task.WhenAny(retry, lost) == lost && !token.IsCancellationRequested)
                        throw new InvalidOperationException("Vite stopped during the rebuild. Run 'dotnet run' to restart.");
                    change = await retry;
                } while (true);
                Console.WriteLine("Restarting desktop app.");
            }
            return 130;
        }
        finally
        {
            if (vite is not null)
            {
                using (vite)
                {
                    if (!vite.HasExited) vite.Kill(entireProcessTree: true);
                    await vite.WaitForExitAsync();
                }
            }
        }
    }

    private static bool IsSource(string? path) =>
        path is not null && Path.GetExtension(path) is ".cs" or ".razor" or ".csproj" &&
        !path.Split(Path.DirectorySeparatorChar).Any(part => part is "bin" or "obj" or "node_modules" or "dist");
}
