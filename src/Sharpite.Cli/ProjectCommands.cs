namespace Sharpite.Cli;

/// <summary>Runs development, binding and diagnostic commands against the selected project.</summary>
internal sealed class ProjectCommands(ProcessRunner processes)
{
    // Let MSBuild select the runner version from the app's package.
    internal Task<int> DevAsync(string[] args, CancellationToken token)
    {
        // Keep explicit SDK targets relative to the caller. Never inspect flags passed to the app.
        var options = args.TakeWhile(arg => arg != "--");
        if (!options.Any(arg => arg == "-p" || arg.Split(['=', ':'], 2)[0] is "--project" or "--file"))
        {
            var (directory, projects) = FindProjects(null);
            if (projects.Length != 1) return InvalidProjectAsync(directory);
            args = ["--project", projects[0], .. args];
        }
        return processes.RunAsync(new(processes.DotNet, ["run", .. args]), token);
    }

    internal Task<int> DoctorAsync(string? path, CancellationToken token)
    {
        var (directory, projects) = FindProjects(path);
        if (path is null && projects.Length == 0) return new Doctor(null, processes).RunAsync(token);
        if (projects.Length != 1) return InvalidProjectAsync(directory);
        return new Doctor(projects[0], processes).RunAsync(token);
    }

    private static Task<int> InvalidProjectAsync(string path)
    {
        Console.Error.WriteLine($"Expected one C# project at '{path}'. Specify a .csproj file with --project.");
        return Task.FromResult(2);
    }

    private static (string Location, string[] Projects) FindProjects(string? path)
    {
        if (path is not null)
        {
            if (Directory.Exists(path)) return (path, Directory.GetFiles(Path.GetFullPath(path), "*.csproj"));
            if (File.Exists(path) && path.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase))
                return (path, [Path.GetFullPath(path)]);
            return (path, []);
        }

        // Stop at the nearest project directory even when ambiguous. A worktree's .git is a file.
        var start = Environment.CurrentDirectory;
        for (var directory = new DirectoryInfo(start); directory is not null; directory = directory.Parent)
        {
            var projects = Directory.GetFiles(directory.FullName, "*.csproj");
            if (projects.Length > 0) return (directory.FullName, projects);
            if (Path.Exists(Path.Combine(directory.FullName, ".git"))) break;
        }
        return (start, []);
    }

    internal async Task<int> BindingsAsync(string? path, bool watch, string? output, bool typescript, CancellationToken token)
    {
        var (directory, projects) = FindProjects(path);
        if (projects.Length != 1) return await InvalidProjectAsync(directory);
        var project = projects[0];
        var root = Path.GetDirectoryName(project)!;
        if (output is not null && string.IsNullOrWhiteSpace(output))
        {
            Console.Error.WriteLine("Specify a directory with --output.");
            return 2;
        }
        var build = new System.Diagnostics.ProcessStartInfo(processes.DotNet, ["build", project, "-t:SharpiteBindings",
            "-p:SharpiteBindingsOnly=true", "-p:SharpiteDevBuild=true", "--nologo", "-clp:NoSummary"])
        {
            WorkingDirectory = root
        };
        // Keep arbitrary paths out of command-line property parsing and scope the override to this project.
        build.Environment["SHARPITE_CLI_PROJECT"] = project;
        build.Environment["SHARPITE_CLI_OUTPUT"] = output is null ? null : Path.GetFullPath(output);
        build.Environment["SHARPITE_CLI_FORMAT"] = typescript ? "ts" : null;
        using var watcher = watch ? new SourceWatcher(root) : null;
        while (true)
        {
            var result = await processes.RunAsync(build, token);
            if (watcher is null) return result;
            if (result != 0) Console.Error.WriteLine("Binding refresh failed. Save a correction to retry.");
            Console.WriteLine("Watching binding sources. Press Ctrl+C to stop.");
            Console.WriteLine($"Refreshing bindings after {await watcher.NextAsync(token)}...");
        }
    }
}
