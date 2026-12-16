using System.Diagnostics;
using System.Security.Cryptography;

namespace Sharpite.Cli;

internal static class Program
{
    private const string Help = """
        Sharpite desktop development

          sharpite dev [--project <path>] [-- <app arguments>]
              Start the same Debug session as dotnet run. Press Ctrl+C to stop.
          sharpite bindings [--project <path>] [--watch]
              Refresh generated clients and IntelliSense without launching the app.
              Use --watch to regenerate after C#, Razor and project edits.
          sharpite doctor [--project <path>]
              Check the SDK, system webview and project frontend prerequisites.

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
                case ["bindings" or "doctor"]:
                case ["bindings" or "doctor", "--project", _]:
                case ["bindings", "--watch"]:
                case ["bindings", "--watch", "--project", _]:
                case ["bindings", "--project", _, "--watch"]:
                    var index = Array.IndexOf(args, "--project");
                    var doctor = args[0] == "doctor";
                    var path = index < 0 ? Environment.CurrentDirectory : args[index + 1];
                    var projects = FindProjects(path);
                    if (doctor && index < 0 && projects.Length == 0) return await new Doctor(null).RunAsync(stop.Token);
                    if (projects.Length != 1)
                    {
                        Console.Error.WriteLine($"Expected one C# project at '{path}'. Specify a .csproj file with --project.");
                        return 2;
                    }
                    return doctor ? await new Doctor(projects[0]).RunAsync(stop.Token)
                        : await BindingsAsync(projects[0], args.Contains("--watch"), stop.Token);
                case ["session", var project, var mode, var generated, var entry, var config, var framework, var rid, .. var pass]
                    when rid.StartsWith("rid=", StringComparison.Ordinal):
                    return await SessionAsync(project, mode, generated, entry, config, framework, rid[4..], pass, stop.Token);
                default:
                    Console.Error.WriteLine("Unknown command or invalid arguments. Run sharpite --help for usage.");
                    return 2;
            }
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { return 130; }
        catch (Exception ex) { Console.Error.WriteLine($"Sharpite: {ex.Message}"); return 1; }
    }

    private static string[] FindProjects(string path)
    {
        if (Directory.Exists(path)) return Directory.GetFiles(Path.GetFullPath(path), "*.csproj");
        if (File.Exists(path) && path.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase))
            return [Path.GetFullPath(path)];
        return [];
    }

    private static Process Start(ProcessStartInfo info)
    {
        info.UseShellExecute = false;
        info.InheritedHandles = [];
        if (OperatingSystem.IsWindows() || OperatingSystem.IsLinux()) info.KillOnParentExit = true;
        return Process.Start(info) ?? throw new InvalidOperationException($"Could not start {info.FileName}.");
    }

    internal static async Task<int> RunAsync(ProcessStartInfo info, CancellationToken token)
    {
        using var child = Start(info);
        var status = await child.SafeHandle.WaitForExitOrKillOnCancellationAsync(token);
        token.ThrowIfCancellationRequested();
        return status.ExitCode;
    }

    private static async Task<int> BindingsAsync(string project, bool watch, CancellationToken token)
    {
        var root = Path.GetDirectoryName(project)!;
        using var watcher = watch ? new SourceWatcher(root) : null;
        while (true)
        {
            var result = await RunAsync(new("dotnet", ["build", project, "-t:SharpiteBindings",
                "-p:SharpiteBindingsOnly=true", "-p:SharpiteDevBuild=true", "--nologo", "-clp:NoSummary"])
            {
                WorkingDirectory = root
            }, token);
            if (watcher is null) return result;
            if (result != 0) Console.Error.WriteLine("Binding refresh failed. Save a correction to retry.");
            Console.WriteLine("Watching binding sources. Press Ctrl+C to stop.");
            Console.WriteLine($"Refreshing bindings after {await watcher.NextAsync(token)}...");
        }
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

            using var watcher = new SourceWatcher(root);
            var types = Path.Combine(generated, "bindings.d.ts");
            Console.WriteLine($"Sharpite dev · {mode} · {Path.GetFileNameWithoutExtension(project)}");
            Console.WriteLine(server is null ? "Watching frontend/ for page reloads." : $"Vite HMR at {server}");
            Console.WriteLine("C#, Razor and project edits refresh bindings and restart the app. Press Ctrl+C to stop.");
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
                var changed = watcher.NextAsync(iteration.Token);
                var first = await Task.WhenAny(run, changed, lost);
                iteration.Cancel();
                if (first == run) return await run;
                try { await run; } catch (OperationCanceledException) { }
                token.ThrowIfCancellationRequested();
                if (first == lost) throw new InvalidOperationException("Vite stopped. Closing the development session.");
                var change = await changed;
                var previous = File.GetLastWriteTimeUtc(types);
                do
                {
                    Console.WriteLine($"Rebuilding after {change}...");
                    var build = new ProcessStartInfo("dotnet", ["build", project, "-c", configuration,
                        "-f", framework, "--nologo", "-v:minimal", "-clp:NoSummary", "-p:SharpiteDevBuild=true"])
                    {
                        WorkingDirectory = root
                    };
                    if (runtime.Length > 0)
                    {
                        build.ArgumentList.Add("-r");
                        build.ArgumentList.Add(runtime);
                    }
                    if (await RunAsync(build, token) == 0) break;
                    Console.Error.WriteLine("Build failed. Fix the errors above and save a C#, Razor or project file to retry.");
                    var retry = watcher.NextAsync(token);
                    if (await Task.WhenAny(retry, lost) == lost && !token.IsCancellationRequested)
                        throw new InvalidOperationException("Vite stopped during the rebuild. Run 'dotnet run' to restart.");
                    change = await retry;
                } while (true);
                if (File.GetLastWriteTimeUtc(types) != previous) Console.WriteLine($"Updated TypeScript declarations: {types}");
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
}
