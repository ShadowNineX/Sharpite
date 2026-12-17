using System.Diagnostics;

namespace Sharpite.Cli;

/// <summary>Starts child processes with the CLI's cancellation and handle inheritance policy.</summary>
internal sealed class ProcessRunner(string? searchPath)
{
    private readonly string[] _directories = (searchPath ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries);

    internal string DotNet => RequireTool("dotnet");
    internal string Node => RequireTool("node");

    private string RequireTool(string name) => FindTool(name) ??
        throw new FileNotFoundException($"Could not find '{name}'. Install it and add its directory to PATH.");

    internal string? FindTool(string name)
    {
        // A checkout can contain a same-named executable. Never search the working directory implicitly.
        var executable = OperatingSystem.IsWindows() ? name + ".exe" : name;
        foreach (var entry in _directories)
        {
            var directory = OperatingSystem.IsWindows() ? entry.Trim('"') : entry;
            if (!Path.IsPathFullyQualified(directory)) continue;
            var candidate = Path.Combine(directory, executable);
            if (!File.Exists(candidate)) continue;
            if (OperatingSystem.IsWindows()) return candidate;
            try
            {
                // This is a read-only mask for GetUnixFileMode. No permissions are granted.
                const UnixFileMode execute = UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute; // sonda-ignore: cs/world-permissions
                if ((File.GetUnixFileMode(candidate) & execute) != 0) return candidate;
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
        return null;
    }

    internal Process Start(ProcessStartInfo info)
    {
        if (!Path.IsPathFullyQualified(info.FileName))
            throw new ArgumentException("Expected an absolute executable path.", nameof(info));
        info.InheritedHandles = [];
        if (OperatingSystem.IsWindows() || OperatingSystem.IsLinux()) info.KillOnParentExit = true;
        return Process.Start(info)!;
    }

    internal async Task<int> RunAsync(ProcessStartInfo info, CancellationToken token)
    {
        using var child = Start(info);
        var status = await child.SafeHandle.WaitForExitOrKillOnCancellationAsync(token);
        token.ThrowIfCancellationRequested();
        return status.ExitCode;
    }
}
