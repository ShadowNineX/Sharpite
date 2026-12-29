using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Sharpite.Cli;

internal sealed class WindowsPackageSigning(string command, string[] arguments, string directory)
{
    private const int MaximumConfigBytes = 32 * 1024;
    private const string Placeholder = "%1";
    private static readonly JsonSerializerOptions RecipeJson = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        AllowDuplicateProperties = false,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        RespectNullableAnnotations = true,
        RespectRequiredConstructorParameters = true
    };

    internal static WindowsPackageSigning Read(string path)
    {
        path = PhysicalFilePath(path);
        using var source = File.OpenRead(path);
        var length = source.Length;
        if (length is 0 or > MaximumConfigBytes)
            throw new InvalidDataException("The signing command JSON must be between 1 and 32768 bytes.");
        var data = new byte[length];
        source.ReadExactly(data);
        if (source.ReadByte() != -1) throw new InvalidDataException("The signing command JSON changed while reading it.");
        ReadOnlySpan<byte> content = data;
        var preamble = System.Text.Encoding.UTF8.Preamble;
        if (content.StartsWith(preamble)) content = content[preamble.Length..];
        var document = JsonSerializer.Deserialize<SignCommand>(content, RecipeJson);
        if (document?.Cmd is not { Length: > 0 } requestedCommand || !Path.IsPathFullyQualified(requestedCommand) ||
            requestedCommand.Any(char.IsControl) || requestedCommand.Contains(Placeholder, StringComparison.Ordinal))
            throw new InvalidDataException("Set cmd to the absolute path of a signing executable.");
        if (document.Args is not { } args || args.Count(arg => arg == Placeholder) != 1 || args.Any(arg =>
            arg is null || arg.Any(char.IsControl) || arg != Placeholder && arg.Contains(Placeholder, StringComparison.Ordinal)))
            throw new InvalidDataException("The signing command args must contain one standalone %1 artifact placeholder.");

        var command = PhysicalFilePath(requestedCommand);
        if (OperatingSystem.IsWindows() && !Path.GetExtension(command).Equals(".exe", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Use an executable signing command with an .exe extension on Windows.");
        return new(command, args, Path.GetDirectoryName(path)!);
    }

    internal async Task SignAppAsync(ProcessRunner processes, WindowsInstallerFiles files, CancellationToken token)
    {
        var app = Path.Combine(files.PayloadDirectory, files.Manifest.Executable);
        await SignAsync(processes, app, token);
        if (WindowsInstallerFiles.ReadTarget(app, isLibrary: false) != files.Target)
            throw new InvalidDataException("The signing command changed the application executable architecture.");
    }

    internal async Task SignAsync(ProcessRunner processes, string path, CancellationToken token)
    {
        var artifact = PhysicalFilePath(path);
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        if (!string.Equals(PhysicalFilePath(command), command, comparison))
            throw new InvalidDataException("The signing executable path changed before invocation.");
        token.ThrowIfCancellationRequested();
        var start = new ProcessStartInfo(command, arguments.Select(arg => arg == Placeholder ? artifact : arg))
        {
            UseShellExecute = false,
            WorkingDirectory = directory
        };
        var status = await processes.RunAsync(start, token);
        if (status != 0) throw new InvalidOperationException($"The Windows signing command exited with code {status}.");
        if (!string.Equals(PhysicalFilePath(path), artifact, comparison))
            throw new InvalidDataException("The signing command redirected the staged artifact path.");
    }

    private static string PhysicalFilePath(string path)
    {
        path = Path.GetFullPath(path);
        var parent = BundleFiles.ResolveDirectory(Path.GetDirectoryName(path)!);
        for (var directory = new DirectoryInfo(parent); directory is not null; directory = directory.Parent)
        {
            if (!directory.Exists || (directory.Attributes & FileAttributes.ReparsePoint) != 0)
                throw new InvalidDataException("The signing command and staged artifacts require existing physical directories.");
        }
        var file = new FileInfo(Path.Combine(parent, Path.GetFileName(path)));
        if (!file.Exists || (file.Attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0 || file.Length == 0)
            throw new InvalidDataException("The signing command and staged artifacts must be nonempty regular files without links.");
        return file.FullName;
    }

    private sealed record SignCommand(string Cmd, string[] Args);
}

internal static class WindowsInstallerOutput
{
    internal static async Task PublishAsync(string compiled, string destination, CancellationToken token)
    {
        var pending = Path.Combine(Path.GetDirectoryName(destination)!, $".sharpite-{Guid.NewGuid():N}{Path.GetExtension(destination)}");
        bool created = false;
        try
        {
            using (var source = File.OpenRead(compiled))
            using (var output = new FileStream(pending, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                created = true;
                await source.CopyToAsync(output, token);
            }
            token.ThrowIfCancellationRequested();
            File.Move(pending, destination);
        }
        finally { if (created) File.Delete(pending); }
    }
}
