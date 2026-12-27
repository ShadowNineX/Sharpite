using System.Diagnostics;

namespace Sharpite;

public sealed partial class SharpiteApp
{
    private static readonly string? developmentRestart = DevelopmentRestart.TakeRequestPath();

    /// <summary>Requests a fresh launch of the current application after Sharpite shuts down.</summary>
    /// <returns>A task that completes when the restart has been scheduled.</returns>
    /// <remarks>The new launch uses the original process arguments and the directory captured when the app was built.
    /// The current app stops its hosted services, disposes its scopes and releases single-instance ownership first.
    /// A shutdown or launch failure propagates from <see cref="Run"/>.</remarks>
    public Task RestartAsync() => DispatchAsync(RequestRestart);

    internal void RequestRestart()
    {
        if (quitting || restart is not null || requestedExitCode.HasValue) return;
        restart = developmentRestart is { } path
            ? () => { using var request = new FileStream(path, FileMode.CreateNew); }
            : CreateReplacement();
        ForceQuit();
    }

    private Action CreateReplacement()
    {
        var executable = Environment.ProcessPath;
        string? imageDirectory = null;
        if (GetAppImageLaunch() is { } image)
        {
            executable = image.Path;
            imageDirectory = image.Directory;
        }
        var start = ReplacementStart(executable, imageDirectory);
        return () =>
        {
            using var replacement = Process.Start(start) ?? throw new InvalidOperationException("Could not relaunch the app.");
        };
    }

    private ProcessStartInfo ReplacementStart(string? executable, string? imageDirectory)
    {
        if (!File.Exists(executable) || !Directory.Exists(launchDirectory))
            throw new InvalidOperationException("The application's launch executable or working directory is unavailable.");

        var args = Environment.GetCommandLineArgs();
        var start = new ProcessStartInfo(executable) { WorkingDirectory = launchDirectory, UseShellExecute = false };
        if (imageDirectory is not null) RemoveAppImageEnvironment(start.Environment, imageDirectory);
        // The muxer consumes the entry assembly path before passing arguments to the app.
        if (string.Equals(Path.GetFileNameWithoutExtension(executable), "dotnet", StringComparison.OrdinalIgnoreCase) &&
            string.Equals(Path.GetExtension(args[0]), ".dll", StringComparison.OrdinalIgnoreCase))
        {
            var entry = Path.GetFullPath(args[0], launchDirectory);
            if (!File.Exists(entry)) throw new InvalidOperationException("The application's entry assembly is unavailable.");
            start.ArgumentList.Add(entry);
        }
        foreach (var arg in args.AsSpan(1)) start.ArgumentList.Add(arg);
        return start;
    }

    private static (string Path, string Directory)? GetAppImageLaunch() =>
        OperatingSystem.IsLinux() && Environment.ProcessPath is { } executable &&
        Environment.GetEnvironmentVariable("APPDIR") is { } directory && IsInsideAppImage(directory, executable) &&
        Environment.GetEnvironmentVariable("APPIMAGE") is { } image && Path.IsPathFullyQualified(image)
            ? (Path.GetFullPath(image), directory) : null;

    private static bool IsInsideAppImage(string directory, string path) =>
        Path.IsPathFullyQualified(directory) && Path.IsPathFullyQualified(path) &&
        Path.GetFullPath(path).StartsWith(Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory)) + '/',
            StringComparison.Ordinal);

    private static void RemoveAppImageEnvironment(IDictionary<string, string?> environment, string directory)
    {
        foreach (var name in new[] { "APPDIR", "APPIMAGE", "ARGV0", "OWD" }) environment.Remove(name);
        foreach (var name in new[] { "PATH", "LD_LIBRARY_PATH", "XDG_DATA_DIRS" })
        {
            if (!environment.TryGetValue(name, out var value) || value is null) continue;
            var retained = value.Split(Path.PathSeparator).Where(path => !IsInsideAppImage(directory, path)).ToArray();
            if (retained.Length == 0) environment.Remove(name);
            else environment[name] = string.Join(Path.PathSeparator, retained);
        }
        foreach (var name in new[] { "GIO_MODULE_DIR", "WEBKIT_INJECTED_BUNDLE_PATH", "GST_PLUGIN_SYSTEM_PATH_1_0", "GST_PLUGIN_SCANNER_1_0" })
            if (environment.TryGetValue(name, out var value) && value is not null && IsInsideAppImage(directory, value))
                environment.Remove(name);
    }
}
