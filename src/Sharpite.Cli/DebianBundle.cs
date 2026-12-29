using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Sharpite.Cli;

/// <summary>Stages a Linux publish directory as a Debian application package.</summary>
internal sealed class DebianBundle(ProcessRunner processes)
{
    private sealed record Manifest(string Package, string Version, string Name, string Executable, string Maintainer,
        string? Description = null, string? Icon = null, string[]? Depends = null, string[]? Schemes = null,
        string[]? MimeTypes = null, FileAssociation[]? FileAssociations = null, CompressionOptions? Compression = null);

    private sealed record CompressionOptions(string Type, int? Level = null);

    internal async Task<int> BuildAsync(string input, string manifestPath, string? output, CancellationToken token)
    {
        if (!OperatingSystem.IsLinux()) throw new PlatformNotSupportedException("Debian packaging requires Linux and dpkg-deb.");
        var dpkg = processes.FindTool("dpkg-deb") ?? throw new FileNotFoundException("Install dpkg-deb and add it to PATH.");
        var manifest = JsonSerializer.Deserialize<Manifest>(File.ReadAllText(manifestPath), BundleFiles.ManifestJson)
            ?? throw new InvalidDataException("Expected a Debian package manifest object.");
        Validate(manifest);
        List<string> arguments = ["--root-owner-group"];
        AddCompressionArguments(arguments, manifest.Compression);
        var application = new LinuxApplicationFiles(manifest.Package, manifest.Name, manifest.Executable,
            manifest.Icon, manifest.Schemes, manifest.MimeTypes, manifest.FileAssociations);
        application.Validate();
        var source = Path.GetFullPath(input);
        var architecture = LinuxPackageFiles.ReadPublishArchitecture(source, manifest.Executable) == LinuxPackageArchitecture.X64
            ? "amd64" : "arm64";

        // The epoch participates in Debian version ordering, but is omitted from package filenames.
        var version = manifest.Version[(manifest.Version.IndexOf(':') + 1)..];
        var destination = BundleFiles.ResolveDestination(source, output ?? $"{manifest.Package}_{version}_{architecture}.deb", ".deb");
        var pending = Path.Combine(Path.GetDirectoryName(destination)!, $".sharpite-{Guid.NewGuid():N}.deb");
        var staging = Directory.CreateTempSubdirectory("sharpite-deb-");
        try
        {
            var root = Path.Combine(staging.FullName, "root");
            LinuxPackageFiles.Stage(root, source, Path.GetDirectoryName(Path.GetFullPath(manifestPath))!, application, token);
            var dependencies = new[] { "libgtk-3-0t64 | libgtk-3-0", "libwebkit2gtk-4.1-0" }.Concat(manifest.Depends ?? []);
            var control = Directory.CreateDirectory(Path.Combine(root, "DEBIAN")).FullName;
            LinuxPackageFiles.WriteMetadata(Path.Combine(control, "control"),
            [
                $"Package: {manifest.Package}", $"Version: {manifest.Version}", "Section: utils", "Priority: optional",
                $"Architecture: {architecture}", $"Maintainer: {manifest.Maintainer}",
                $"Depends: {string.Join(", ", dependencies)}", $"Description: {manifest.Description ?? manifest.Name}"
            ]);
            LinuxPackageFiles.NormalizeDirectoryModes(root);

            arguments.AddRange(["--build", root, pending]);
            var status = await processes.RunAsync(new ProcessStartInfo(dpkg, arguments), token);
            if (status != 0) return status;
            token.ThrowIfCancellationRequested();
            File.Move(pending, destination);
            Console.WriteLine(destination);
            return 0;
        }
        finally
        {
            File.Delete(pending);
            staging.Delete(recursive: true);
        }
    }

    private static void AddCompressionArguments(List<string> arguments, CompressionOptions? compression)
    {
        if (compression is null) return;

        int? maxLevel = compression.Type switch
        {
            "gzip" or "xz" => 9,
            "zstd" => 22,
            "none" => null,
            _ => throw new ArgumentException("Set compression.type to gzip, xz, zstd or none.")
        };
        arguments.AddRange(["-Z", compression.Type]);
        if (compression.Level is not { } level) return;
        if (maxLevel is null) throw new ArgumentException("Omit compression.level when compression.type is none.");
        if (level < 0 || level > maxLevel)
            throw new ArgumentException($"Set compression.level between 0 and {maxLevel.Value.ToString(CultureInfo.InvariantCulture)} for {compression.Type}.");
        arguments.AddRange(["-z", level.ToString(CultureInfo.InvariantCulture)]);
    }

    private static void Validate(Manifest manifest)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(manifest.Package);
        ArgumentException.ThrowIfNullOrWhiteSpace(manifest.Version);
        if (!Regex.IsMatch(manifest.Package, @"\A[a-z0-9][a-z0-9+.-]+\z", RegexOptions.NonBacktracking))
            throw new ArgumentException("Use a Debian package name with at least two lowercase letters, digits, plus signs, dots or hyphens.");
        if (!Regex.IsMatch(manifest.Version, @"\A(?:[0-9]+:)?[0-9][a-zA-Z0-9.+~-]*\z", RegexOptions.NonBacktracking))
            throw new ArgumentException("Use a Debian version starting with a digit, with an optional numeric epoch.");
        LinuxPackageFiles.ValidateLine(manifest.Maintainer, "maintainer");
        if (manifest.Description is not null) LinuxPackageFiles.ValidateLine(manifest.Description, "description");
        foreach (var dependency in manifest.Depends ?? []) LinuxPackageFiles.ValidateLine(dependency, "depends");
    }
}
