using System.Diagnostics;

namespace Sharpite;

/// <summary>Operations a local window may perform on a registered command.</summary>
[Flags]
public enum ShellAccess
{
    /// <summary>No shell operations.</summary>
    None = 0,
    /// <summary>Run the command and collect its output and exit status.</summary>
    Execute = 1,
    /// <summary>Start the command and stream its output.</summary>
    Spawn = 2,
    /// <summary>Write to or close the input of a command spawned by this document.</summary>
    Write = 4,
    /// <summary>Terminate a command spawned by this document.</summary>
    Kill = 8
}

/// <summary>Host-owned launch settings for a named command.</summary>
public sealed class ShellCommandOptions
{
    internal readonly Dictionary<string, ShellLaunchProfileOptions> Profiles = new(StringComparer.Ordinal);
    /// <summary>Arguments always inserted before any supplied by the page.</summary>
    public IReadOnlyList<string> FixedArguments { get; set; } = [];

    /// <summary>Accepts the page's argument list. Without a validator, only an empty list is allowed.</summary>
    /// <remarks>The callback runs on a worker thread and may be called concurrently.</remarks>
    public Func<IReadOnlyList<string>, bool>? ValidateArguments { get; set; }

    /// <summary>Absolute or app-relative working directory. Defaults to the executable's directory.</summary>
    public string? WorkingDirectory { get; set; }

    /// <summary>Explicit child environment. The host environment is omitted except for Windows SystemRoot.</summary>
    public IDictionary<string, string> Environment { get; } = new Dictionary<string, string>(StringComparer.Ordinal);

    /// <summary>Registers a named host-owned working directory and environment overlay.</summary>
    /// <param name="name">Profile name separately granted to each window.</param>
    /// <param name="configure">Host-owned profile settings.</param>
    /// <returns>These options.</returns>
    public ShellCommandOptions AddProfile(string name, Action<ShellLaunchProfileOptions> configure)
    {
        ShellCommand.ValidateName(name);
        ArgumentNullException.ThrowIfNull(configure);
        var profile = new ShellLaunchProfileOptions();
        configure(profile);
        if (!Profiles.TryAdd(name, profile)) throw new ArgumentException("Duplicate command profile.", nameof(name));
        return this;
    }
}

/// <summary>Host-owned launch settings selected by a named command profile.</summary>
public sealed class ShellLaunchProfileOptions
{
    /// <summary>Absolute or app-relative working directory; null retains the command default.</summary>
    public string? WorkingDirectory { get; set; }
    /// <summary>Host-owned values overlaid on the command's explicit environment.</summary>
    public IDictionary<string, string> Environment { get; } = new Dictionary<string, string>(StringComparer.Ordinal);
}

public sealed partial class SharpiteBuilder
{
    internal readonly Dictionary<string, ShellCommand> ShellCommands = new(StringComparer.Ordinal);

    /// <summary>Registers a named executable for separately permitted local windows.</summary>
    /// <param name="name">Name used by frontend callers.</param>
    /// <param name="executable">Absolute executable path or a path relative to the app directory.</param>
    /// <param name="configure">Host-owned arguments, working directory and environment.</param>
    /// <returns>This builder.</returns>
    public SharpiteBuilder RegisterCommand(string name, string executable, Action<ShellCommandOptions>? configure = null)
    {
        ShellCommand.ValidateName(name);
        var options = new ShellCommandOptions();
        configure?.Invoke(options);
        if (!ShellCommands.TryAdd(name, ShellCommand.Create(executable, options)))
            throw new ArgumentException("A command with this name is already registered.", nameof(name));
        return this;
    }
}

public sealed partial class WindowOptions
{
    internal readonly Dictionary<string, ShellAccess> ShellGrants = new(StringComparer.Ordinal);
    internal readonly Dictionary<string, HashSet<string>> ShellProfileGrants = new(StringComparer.Ordinal);

    /// <summary>Allows a local window to select a named profile for a separately granted command.</summary>
    /// <param name="name">Registered command name.</param>
    /// <param name="profile">Host-configured profile name.</param>
    /// <returns>These options.</returns>
    public WindowOptions AllowCommandProfile(string name, string profile)
    {
        ShellCommand.ValidateName(name);
        ShellCommand.ValidateName(profile);
        if (!ShellProfileGrants.TryGetValue(name, out var profiles)) ShellProfileGrants.Add(name, profiles = new(StringComparer.Ordinal));
        profiles.Add(profile);
        return this;
    }

    internal bool AllowsCommandProfile(string name, string profile) =>
        ShellProfileGrants.TryGetValue(name, out var profiles) && profiles.Contains(profile);

    /// <summary>Grants the specified operations on one registered command to this local window.</summary>
    /// <param name="name">Registered command name.</param>
    /// <param name="access">Operations to grant. Calling this again adds to the existing grant.</param>
    /// <returns>These options.</returns>
    public WindowOptions AllowCommand(string name, ShellAccess access)
    {
        ShellCommand.ValidateName(name);
        if (access == ShellAccess.None || (access & ~(ShellAccess.Execute | ShellAccess.Spawn | ShellAccess.Write | ShellAccess.Kill)) != 0)
            throw new ArgumentOutOfRangeException(nameof(access));
        ShellGrants[name] = ShellGrants.GetValueOrDefault(name) | access;
        return this;
    }
}

internal sealed record ShellCommand(string Executable, string WorkingDirectory, string[] FixedArguments,
    Func<IReadOnlyList<string>, bool>? ValidateArguments, KeyValuePair<string, string>[] Environment,
    IReadOnlyDictionary<string, ShellLaunchProfile> Profiles)
{
    internal const int ArgumentLimit = 128;
    internal static void ValidateName(string name)
    {
        ArgumentNullException.ThrowIfNull(name);
        if (name.Length is 0 or > 80 || name.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('.' or '-' or '_')))
            throw new ArgumentException("Use letters, numbers, periods, underscores or hyphens for the command name.", nameof(name));
    }

    internal static ShellCommand Create(string executable, ShellCommandOptions options)
    {
        var path = ResolvePath(executable);
        var arguments = options.FixedArguments.ToArray();
        ValidateArgumentList(arguments);
        var environment = options.Environment.ToArray();
        if (environment.Any(pair => pair.Key.Length == 0 || pair.Key.AsSpan().ContainsAny('=', '\0') ||
                pair.Value is null || pair.Value.Contains('\0')))
            throw new ArgumentException("Invalid child environment.");
        var directory = options.WorkingDirectory is null
            ? Path.GetDirectoryName(path) ?? throw new ArgumentException("Expected an executable file path.", nameof(executable))
            : ResolvePath(options.WorkingDirectory);
        var profiles = options.Profiles.ToDictionary(pair => pair.Key, pair =>
        {
            var values = pair.Value.Environment.ToArray();
            if (values.Any(item => item.Key.Length == 0 || item.Key.AsSpan().ContainsAny('=', '\0') ||
                item.Value is null || item.Value.Contains('\0'))) throw new ArgumentException("Invalid profile environment.");
            return new ShellLaunchProfile(pair.Value.WorkingDirectory is null ? directory : ResolvePath(pair.Value.WorkingDirectory), values);
        }, StringComparer.Ordinal);
        return new(path, directory, arguments, options.ValidateArguments, environment, profiles);
    }

    internal ProcessStartInfo Prepare(string[] arguments, string? profile = null)
    {
        ShellLaunchProfile? selected = null;
        if (profile is not null && !Profiles.TryGetValue(profile, out selected)) throw new ShellAccessException();
        ValidateArgumentList(FixedArguments.Concat(arguments).ToArray());
        if (!(ValidateArguments?.Invoke(Array.AsReadOnly(arguments)) ?? (arguments.Length == 0)))
            throw new ShellAccessException();
        if (!File.Exists(Executable)) throw new FileNotFoundException("The registered executable is unavailable.");
        var start = new ProcessStartInfo(Executable)
        {
            WorkingDirectory = selected?.WorkingDirectory ?? WorkingDirectory,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        start.Environment.Clear();
        if (OperatingSystem.IsWindows() && System.Environment.GetEnvironmentVariable("SystemRoot") is { } systemRoot)
            start.Environment["SystemRoot"] = systemRoot;
        foreach (var (name, value) in Environment) start.Environment[name] = value;
        if (selected is not null) foreach (var (name, value) in selected.Environment) start.Environment[name] = value;
        foreach (var argument in FixedArguments) start.ArgumentList.Add(argument);
        foreach (var argument in arguments) start.ArgumentList.Add(argument);
        return start;
    }

    private static void ValidateArgumentList(string[] args)
    {
        if (args.Length > ArgumentLimit || args.Any(value => value is null || value.Contains('\0')) ||
            args.Sum(value => (long)value.Length + 1) > 24_000)
            throw new ArgumentException("Invalid command argument list.");
    }

    private static string ResolvePath(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        if (Path.IsPathFullyQualified(path)) return Path.GetFullPath(path);
        if (Path.IsPathRooted(path) || path.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar).Contains(".."))
            throw new ArgumentException("Use an absolute path or a path inside the app directory.", nameof(path));
        return Path.GetFullPath(path, AppContext.BaseDirectory);
    }
}

internal sealed record ShellLaunchProfile(string WorkingDirectory, KeyValuePair<string, string>[] Environment);

internal sealed class ShellAccessException : Exception;
