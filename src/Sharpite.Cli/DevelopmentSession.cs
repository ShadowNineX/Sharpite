using System.Diagnostics;
using System.Security.Cryptography;

namespace Sharpite.Cli;

/// <summary>Project settings and app arguments supplied by the SharpiteRun target.</summary>
internal sealed record DevelopmentOptions(string Project, string Mode, string Generated, string Entry,
    string Configuration, string Framework, string Runtime, string Frontend, string[] Arguments, bool WatchDirectories)
{
    internal string Root => Path.GetDirectoryName(Project)!;
    internal string FrontendName => Path.GetRelativePath(Root, Frontend);
}

/// <summary>Supervises the app and optional Vite server across source changes and failed builds.</summary>
internal sealed class DevelopmentSession(ProcessRunner processes)
{
    internal async Task<int> RunAsync(DevelopmentOptions options, CancellationToken token)
    {
        Process? vite = null;
        using var watching = CancellationTokenSource.CreateLinkedTokenSource(token);
        try
        {
            string? server = null;
            if (options.Mode == "Vite")
            {
                var nonce = Convert.ToHexString(RandomNumberGenerator.GetBytes(24));
                vite = StartVite(options, nonce);
                server = await WaitForViteAsync(vite, nonce, token);
            }

            var extraDirectories = options.WatchDirectories
                ? File.ReadAllLines(Path.Combine(options.Generated, "dev-watch-directories.txt"))
                : [];
            using var watcher = new SourceWatcher(options.Root, extraDirectories);
            Console.WriteLine($"Sharpite dev · {options.Mode} · {Path.GetFileNameWithoutExtension(options.Project)}");
            Console.WriteLine(server is null ? $"Watching {options.FrontendName}/ for page reloads." : $"Vite HMR at {server}");
            Console.WriteLine("C#, Razor and project edits refresh bindings and restart the app. Press Ctrl+C to stop.");
            var lost = vite?.WaitForExitAsync(token) ?? Task.Delay(Timeout.Infinite, token);
            Task<string>? changed = null;
            while (!token.IsCancellationRequested)
            {
                using var iteration = CancellationTokenSource.CreateLinkedTokenSource(token);
                var launch = Guid.NewGuid();
                var request = DevelopmentRestart.PathFor(launch);
                try
                {
                    var run = processes.RunAsync(CreateApp(options, server, launch), iteration.Token);
                    // Keep a pending save across an app-requested restart and its debounce interval.
                    changed ??= watcher.NextAsync(watching.Token);
                    var first = await Task.WhenAny(run, changed, lost);
                    iteration.Cancel();
                    if (first == run)
                    {
                        var exitCode = await run;
                        if (exitCode != 0 || !File.Exists(request)) return exitCode;
                        if (lost.IsCompleted) throw new InvalidOperationException("Vite stopped. Closing the development session.");
                        Console.WriteLine("Restarting desktop app.");
                        continue;
                    }
                    try { await run; } catch (OperationCanceledException) { }
                    token.ThrowIfCancellationRequested();
                    if (first == lost) throw new InvalidOperationException("Vite stopped. Closing the development session.");
                    await RebuildAsync(options, watcher, lost, await changed, token);
                    changed = null;
                }
                finally { if (File.Exists(request)) File.Delete(request); }
            }
            return 130;
        }
        finally
        {
            await watching.CancelAsync();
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

    private Process StartVite(DevelopmentOptions options, string nonce)
    {
        const string script = "node_modules/@sharpite/vite/dist/dev.js";
        if (!File.Exists(Path.Combine(options.Frontend, script)))
            throw new FileNotFoundException($"Missing @sharpite/vite. Run 'bun install' in {options.FrontendName}/.");
        var info = new ProcessStartInfo(processes.Node, [script])
        {
            WorkingDirectory = options.Frontend,
            RedirectStandardOutput = true
        };
        info.Environment["SHARPITE_DEV_TOKEN"] = nonce;
        info.Environment["SHARPITE_BINDINGS"] = options.Generated;
        return processes.Start(info);
    }

    private static async Task<string> WaitForViteAsync(Process vite, string nonce, CancellationToken token)
    {
        using var ready = CancellationTokenSource.CreateLinkedTokenSource(token);
        ready.CancelAfter(TimeSpan.FromSeconds(30));
        string? line;
        try { line = await vite.StandardOutput.ReadLineAsync(ready.Token); }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            throw new TimeoutException($"Vite did not start within 30 seconds. Check vite.config.ts in {vite.StartInfo.WorkingDirectory} and the Vite log above.");
        }
        if (line?.Split(' ') is not ["SHARPITE_READY", var url, var echo] || echo != nonce ||
            !Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme != "http" || uri.Host != "127.0.0.1")
            throw new InvalidOperationException($"Vite startup failed. Check vite.config.ts and run 'bun install' in {vite.StartInfo.WorkingDirectory}.");
        _ = vite.StandardOutput.BaseStream.CopyToAsync(Stream.Null, token);
        return url;
    }

    private ProcessStartInfo CreateApp(DevelopmentOptions options, string? server, Guid launch)
    {
        var app = OperatingSystem.IsWindows() && options.Entry.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)
            ? new ProcessStartInfo(Path.GetFullPath(options.Entry), options.Arguments)
            : new ProcessStartInfo(processes.DotNet, [options.Entry, .. options.Arguments]);
        app.WorkingDirectory = options.Root;
        app.Environment["SHARPITE_DEV_ROOT"] = options.Frontend;
        app.Environment["SHARPITE_DEV_URL"] = server;
        app.Environment[DevelopmentRestart.Variable] = launch.ToString("N");
        return app;
    }

    private async Task RebuildAsync(DevelopmentOptions options, SourceWatcher watcher, Task lost, string change, CancellationToken token)
    {
        var types = Path.Combine(options.Generated, "bindings.d.ts");
        var previous = File.GetLastWriteTimeUtc(types);
        do
        {
            Console.WriteLine($"Rebuilding after {change}...");
            var build = new ProcessStartInfo(processes.DotNet, ["build", options.Project, "-c", options.Configuration,
                "-f", options.Framework, "--nologo", "-v:minimal", "-clp:NoSummary", "-p:SharpiteDevBuild=true"])
            {
                WorkingDirectory = options.Root
            };
            if (options.Runtime.Length > 0)
            {
                build.ArgumentList.Add("-r");
                build.ArgumentList.Add(options.Runtime);
            }
            if (await processes.RunAsync(build, token) == 0) break;
            Console.Error.WriteLine("Build failed. Fix the errors above and save a C#, Razor or project file to retry.");
            var retry = watcher.NextAsync(token);
            if (await Task.WhenAny(retry, lost) == lost && !token.IsCancellationRequested)
                throw new InvalidOperationException("Vite stopped during the rebuild. Run 'dotnet run' to restart.");
            change = await retry;
        } while (true);
        if (File.GetLastWriteTimeUtc(types) != previous) Console.WriteLine($"Updated TypeScript declarations: {types}");
        Console.WriteLine("Restarting desktop app.");
    }
}
