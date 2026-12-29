using System.Diagnostics;
using System.Globalization;
using System.IO.Compression;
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
    private sealed record RecompressionTools(string Archiver, string Compressor);

    internal async Task<int> BuildAsync(string input, string manifestPath, string? output, CancellationToken token)
    {
        if (!OperatingSystem.IsLinux()) throw new PlatformNotSupportedException("Debian packaging requires Linux and dpkg-deb.");
        var dpkg = processes.FindTool("dpkg-deb") ?? throw new FileNotFoundException("Install dpkg-deb and add it to PATH.");
        var manifest = JsonSerializer.Deserialize<Manifest>(File.ReadAllText(manifestPath), BundleFiles.ManifestJson)
            ?? throw new InvalidDataException("Expected a Debian package manifest object.");
        Validate(manifest);
        var compression = manifest.Compression;
        ValidateCompression(compression);
        var recompression = compression switch
        {
            { Type: "bzip2" } => new RecompressionTools(RequireCompressionTool("ar"), RequireCompressionTool("bzip2")),
            { Type: "zstd", Level: < 0 } => new RecompressionTools(RequireCompressionTool("ar"), RequireCompressionTool("zstd")),
            _ => null
        };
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

            var status = recompression is not null && compression is not null
                ? await BuildRecompressedAsync(dpkg, root, staging.FullName, pending, compression, recompression, token)
                : await BuildNativeAsync(dpkg, root, pending, compression, token);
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

    private Task<int> BuildNativeAsync(string dpkg, string root, string output, CompressionOptions? compression,
        CancellationToken token)
    {
        List<string> arguments = ["--root-owner-group"];
        if (compression is not null)
        {
            arguments.AddRange(["-Z", compression.Type]);
            if (compression.Level is { } level)
                arguments.AddRange(["-z", level.ToString(CultureInfo.InvariantCulture)]);
        }
        arguments.AddRange(["--build", root, output]);
        return processes.RunAsync(new ProcessStartInfo(dpkg, arguments), token);
    }

    private async Task<int> BuildRecompressedAsync(string dpkg, string root, string scratch, string output,
        CompressionOptions compression, RecompressionTools tools, CancellationToken token)
    {
        // Retain dpkg-deb's tar bytes and validation, including package ownership and link metadata.
        var uncompressed = Path.Combine(scratch, "uncompressed.deb");
        var status = await BuildNativeAsync(dpkg, root, uncompressed, new CompressionOptions("none", 0), token);
        if (status != 0) return status;

        const string version = "debian-binary";
        const string control = "control.tar";
        const string data = "data.tar";
        var members = Directory.CreateDirectory(Path.Combine(scratch, "members")).FullName;
        status = await processes.RunAsync(new ProcessStartInfo(tools.Archiver, ["x", uncompressed, version, control, data])
            { WorkingDirectory = members }, token);
        if (status != 0) return status;

        string controlMember, dataMember;
        if (compression is { Type: "zstd", Level: { } level })
        {
            controlMember = control + ".zst";
            dataMember = data + ".zst";
            var fast = (-level).ToString(CultureInfo.InvariantCulture);
            status = await processes.RunAsync(new ProcessStartInfo(tools.Compressor, ["-q", "--fast=" + fast, control, data])
                { WorkingDirectory = members }, token);
        }
        else
        {
            // Debian readers accept bzip2 data members, but require a different compressor for control.
            controlMember = control + ".gz";
            dataMember = data + ".bz2";
            await using (var input = File.OpenRead(Path.Combine(members, control)))
            await using (var gzip = new GZipStream(File.Create(Path.Combine(members, controlMember)), CompressionLevel.Optimal))
                await input.CopyToAsync(gzip, token);

            var blockSize = (compression.Level ?? 9).ToString(CultureInfo.InvariantCulture);
            var compress = new ProcessStartInfo(tools.Compressor, ["-k", "-" + blockSize, data]) { WorkingDirectory = members };
            compress.Environment.Remove("BZIP");
            compress.Environment.Remove("BZIP2");
            status = await processes.RunAsync(compress, token);
        }
        if (status != 0) return status;

        return await processes.RunAsync(new ProcessStartInfo(tools.Archiver, ["crD", output, version, controlMember, dataMember])
            { WorkingDirectory = members }, token);
    }

    private string RequireCompressionTool(string name) => processes.FindTool(name) ??
        throw new FileNotFoundException($"Install {name} and add it to PATH to use the configured Debian compression.");

    private static void ValidateCompression(CompressionOptions? compression)
    {
        if (compression is null) return;

        (int Min, int Max)? bounds = compression.Type switch
        {
            "gzip" or "xz" => (0, 9),
            "zstd" => (-131072, 22),
            "bzip2" => (1, 9),
            "none" => null,
            _ => throw new ArgumentException("Set compression.type to gzip, xz, zstd, bzip2 or none.")
        };
        if (compression.Level is not { } level) return;
        if (bounds is not { } range) throw new ArgumentException("Omit compression.level when compression.type is none.");
        if (level < range.Min || level > range.Max)
            throw new ArgumentException(FormattableString.Invariant(
                $"Set compression.level between {range.Min} and {range.Max} for {compression.Type}."));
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
