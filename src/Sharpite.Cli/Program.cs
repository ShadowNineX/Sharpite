using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Threading.Channels;

namespace Sharpite.Cli;

internal static class Program
{
    internal static async Task<int> Main(string[] args)
    {
        using var stop = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) => { e.Cancel = true; stop.Cancel(); };
        try
        {
            switch (args)
            {
                case ["assets", .. var options]:
                    await Packaging.CreateAsync(options, stop.Token);
                    return 0;
                case ["dev", .. var run]:
                    // Let MSBuild select the runner version from the app's package.
                    return await RunAsync(new("dotnet", ["run", .. run]), stop.Token);
                case ["session", var project, var mode, var generated, var dll, .. var pass]:
                    return await SessionAsync(project, mode, generated, dll, pass, stop.Token);
                case ["doctor"]:
                    Console.WriteLine($"Sharpite on {RuntimeInformation.RuntimeIdentifier}, .NET {Environment.Version}");
                    Console.WriteLine(OperatingSystem.IsWindows() ? "System engine: WebView2 Evergreen" :
                        OperatingSystem.IsMacOS() ? "System engine: WKWebView" : "System engine: GTK 3 and WebKitGTK 4.1");
                    return await RunAsync(new("dotnet", ["--list-sdks"]), stop.Token);
                default:
                    Console.WriteLine("Usage: sharpite dev [--project <path>] [-- <app arguments>] | sharpite doctor");
                    return args.Length > 0 ? 2 : 0;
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

    private static async Task<int> SessionAsync(string project, string mode, string generated, string dll,
        string[] args, CancellationToken token)
    {
        var root = Path.GetDirectoryName(project)!;
        var frontend = Path.Combine(root, "frontend");
        Process? vite = null;
        try
        {
            string? server = null;
            if (mode == "Vite")
            {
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
                var line = await vite.StandardOutput.ReadLineAsync(ready.Token);
                if (line?.Split(' ') is not ["SHARPITE_READY", var url, var echo] || echo != nonce ||
                    !Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme != "http" || uri.Host != "127.0.0.1")
                    throw new InvalidOperationException("Vite startup handshake failed. Check the project's frontend dependencies.");
                server = url;
                _ = vite.StandardOutput.BaseStream.CopyToAsync(Stream.Null, token);
            }

            var changes = Channel.CreateBounded<bool>(1);
            using var watcher = new FileSystemWatcher(root) { IncludeSubdirectories = true };
            void Changed(object sender, FileSystemEventArgs e)
            {
                if (Path.GetExtension(e.Name) is not (".cs" or ".razor" or ".csproj")) return;
                if (Path.GetRelativePath(root, e.FullPath).Split(Path.DirectorySeparatorChar)
                    .Any(part => part is "bin" or "obj" or "node_modules" or "dist")) return;
                changes.Writer.TryWrite(true);
            }
            watcher.Changed += Changed;
            watcher.Renamed += Changed;
            watcher.Created += Changed;
            watcher.Deleted += Changed;
            watcher.EnableRaisingEvents = true;
            Console.WriteLine($"Sharpite dev · {mode} · {Path.GetFileNameWithoutExtension(project)}");
            while (!token.IsCancellationRequested)
            {
                using var iteration = CancellationTokenSource.CreateLinkedTokenSource(token);
                var app = new ProcessStartInfo("dotnet", [dll, .. args]) { WorkingDirectory = root };
                app.Environment["SHARPITE_DEV_ROOT"] = frontend;
                app.Environment["SHARPITE_DEV_URL"] = server;
                var run = RunAsync(app, iteration.Token);
                var changed = changes.Reader.ReadAsync(iteration.Token).AsTask();
                var lost = vite?.WaitForExitAsync(iteration.Token) ?? Task.Delay(Timeout.Infinite, iteration.Token);
                var first = await Task.WhenAny(run, changed, lost);
                iteration.Cancel();
                if (first == run) return await run;
                try { await run; } catch (OperationCanceledException) { }
                token.ThrowIfCancellationRequested();
                if (first == lost) throw new InvalidOperationException("Vite stopped. Closing the development session.");
                do
                {
                    await Task.Delay(240, token);
                    while (changes.Reader.TryRead(out _)) { }
                    if (await RunAsync(new("dotnet", ["build", project, "--no-restore", "-p:SharpiteDevBuild=true"]), token) == 0) break;
                    Console.Error.WriteLine("Build failed. Edit a source file to retry.");
                    await changes.Reader.ReadAsync(token);
                } while (true);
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
