namespace Sharpite.Cli;

/// <summary>Runs development, binding and diagnostic commands against the selected project.</summary>
internal sealed class ProjectCommands(ProcessRunner processes)
{
    // Let MSBuild select the runner version from the app's package.
    internal Task<int> DevAsync(string[] args, CancellationToken token) =>
        processes.RunAsync(new(processes.DotNet, ["run", .. args]), token);

    internal Task<int> DoctorAsync(string? path, CancellationToken token)
    {
        var projects = FindProjects(path ?? Environment.CurrentDirectory);
        if (path is null && projects.Length == 0) return new Doctor(null, processes).RunAsync(token);
        if (projects.Length != 1) return InvalidProjectAsync(path);
        return new Doctor(projects[0], processes).RunAsync(token);
    }

    private static Task<int> InvalidProjectAsync(string? path)
    {
        Console.Error.WriteLine($"Expected one C# project at '{path ?? Environment.CurrentDirectory}'. Specify a .csproj file with --project.");
        return Task.FromResult(2);
    }

    private static string[] FindProjects(string path)
    {
        if (Directory.Exists(path)) return Directory.GetFiles(Path.GetFullPath(path), "*.csproj");
        if (File.Exists(path) && path.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase))
            return [Path.GetFullPath(path)];
        return [];
    }

    internal async Task<int> BindingsAsync(string? path, bool watch, CancellationToken token)
    {
        var projects = FindProjects(path ?? Environment.CurrentDirectory);
        if (projects.Length != 1) return await InvalidProjectAsync(path);
        var project = projects[0];
        var root = Path.GetDirectoryName(project)!;
        using var watcher = watch ? new SourceWatcher(root) : null;
        while (true)
        {
            var result = await processes.RunAsync(new(processes.DotNet, ["build", project, "-t:SharpiteBindings",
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
}
