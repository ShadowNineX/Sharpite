using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Sharpite.Cli;

/// <summary>Packages a prebuilt Linux application with the distribution's RPM tools.</summary>
internal sealed class RpmBundle(ProcessRunner processes)
{
    private sealed record Manifest(string Package, string Version, string Name, string Executable, string License,
        string Release = "1", int? Epoch = null, string? Description = null, string? Maintainer = null,
        string? Homepage = null, string? Icon = null, string[]? Depends = null, string[]? Recommends = null,
        string[]? Provides = null, string[]? Conflicts = null, string[]? Obsoletes = null,
        string[]? Schemes = null, string[]? MimeTypes = null, FileAssociation[]? FileAssociations = null,
        CompressionOptions? Compression = null);

    private sealed record CompressionOptions(string Type, int? Level = null);

    internal async Task<int> BuildAsync(string input, string manifestPath, string? output, CancellationToken token)
    {
        if (!OperatingSystem.IsLinux()) throw new PlatformNotSupportedException("RPM packaging requires Linux and rpmbuild.");
        var rpmbuild = processes.FindTool("rpmbuild") ?? throw new FileNotFoundException("Install rpmbuild and add it to PATH.");
        var manifest = JsonSerializer.Deserialize<Manifest>(File.ReadAllText(manifestPath), BundleFiles.ManifestJson)
            ?? throw new InvalidDataException("Expected an RPM package manifest object.");
        Validate(manifest);
        var compression = GetPayloadMode(manifest.Compression);
        var application = new LinuxApplicationFiles(manifest.Package, manifest.Name, manifest.Executable,
            manifest.Icon, manifest.Schemes, manifest.MimeTypes, manifest.FileAssociations);
        application.Validate();
        var source = Path.GetFullPath(input);
        var architecture = LinuxPackageFiles.ReadPublishArchitecture(source, manifest.Executable) == LinuxPackageArchitecture.X64
            ? "x86_64" : "aarch64";
        var filename = $"{manifest.Package}-{manifest.Version}-{manifest.Release}.{architecture}.rpm";
        var destination = BundleFiles.ResolveDestination(source, output ?? filename, ".rpm");
        var pending = Path.Combine(Path.GetDirectoryName(destination)!, $".sharpite-{Guid.NewGuid():N}.rpm");
        var staging = Directory.CreateTempSubdirectory("sharpite-rpm-");
        try
        {
            var payload = Path.Combine(staging.FullName, "payload");
            LinuxPackageFiles.Stage(payload, source, Path.GetDirectoryName(Path.GetFullPath(manifestPath))!, application, token);
            LinuxPackageFiles.NormalizeDirectoryModes(payload);
            var spec = Path.Combine(staging.FullName, "app.spec");
            LinuxPackageFiles.WriteMetadata(spec, Spec(manifest, payload));
            Directory.CreateDirectory(Path.Combine(staging.FullName, "tmp"));

            List<string> arguments =
            [
                "-bb", "--target", architecture,
                "--define", "_topdir %{getenv:SHARPITE_RPM_TOPDIR}",
                "--define", "_rpmdir %{_topdir}/RPMS",
                "--define", "_tmppath %{_topdir}/tmp",
                "--define", "_build_id_links none",
                "--define", "debug_package %{nil}",
                // Distributions may strip or rewrite binaries in this macro.
                // Published .NET single-file apphosts must retain their payload.
                "--define", "__os_install_post %{nil}"
            ];
            if (compression is not null) arguments.AddRange(["--define", $"_binary_payload {compression}"]);
            arguments.Add(spec);
            var build = new ProcessStartInfo(rpmbuild, arguments);
            build.Environment["SHARPITE_RPM_TOPDIR"] = staging.FullName;
            build.Environment["SHARPITE_RPM_PAYLOAD"] = payload;
            var status = await processes.RunAsync(build, token);
            if (status != 0) return status;

            var built = Path.Combine(staging.FullName, "RPMS", architecture, filename);
            using (var sourcePackage = File.OpenRead(built))
            using (var stagedPackage = new FileStream(pending, System.IO.FileMode.CreateNew, FileAccess.Write))
                await sourcePackage.CopyToAsync(stagedPackage, token);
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

    private static string? GetPayloadMode(CompressionOptions? compression)
    {
        if (compression is null) return null;

        (string Backend, int Min, int Max) mode = compression.Type switch
        {
            "gzip" => ("gzdio", 0, 9),
            "xz" => ("xzdio", 0, 9),
            "zstd" => ("zstdio", 0, 22),
            "bzip2" => ("bzdio", 1, 9),
            "none" => ("ufdio", 0, 0),
            _ => throw new ArgumentException("Set compression.type to gzip, xz, zstd, bzip2 or none.")
        };
        if (compression.Level is not { } level) return $"w.{mode.Backend}";
        if (compression.Type == "none") throw new ArgumentException("Omit compression.level when compression.type is none.");
        if (compression.Type == "zstd" && level < 0)
            throw new ArgumentException("The RPM toolchain does not support negative Zstandard levels. Set compression.level between 0 and 22 for zstd.");
        if (level < mode.Min || level > mode.Max)
            throw new ArgumentException(FormattableString.Invariant(
                $"Set compression.level between {mode.Min} and {mode.Max} for {compression.Type}."));
        return FormattableString.Invariant($"w{level}.{mode.Backend}");
    }

    private static void Validate(Manifest manifest)
    {
        if (!Regex.IsMatch(manifest.Package, @"\A[A-Za-z0-9][A-Za-z0-9+._-]*\z", RegexOptions.NonBacktracking))
            throw new ArgumentException("Use an RPM package name with letters, digits, plus signs, dots, underscores or hyphens.");
        const string versionField = @"\A[0-9][a-zA-Z0-9.+_~^]*\z";
        if (!Regex.IsMatch(manifest.Version, versionField, RegexOptions.NonBacktracking) || !Regex.IsMatch(manifest.Release, versionField, RegexOptions.NonBacktracking))
            throw new ArgumentException("Use a separate RPM version and release starting with a digit. Use epoch for a version epoch.");
        if (manifest.Epoch is < 0) throw new ArgumentOutOfRangeException(nameof(manifest.Epoch));
        LinuxPackageFiles.ValidateLine(manifest.License, "license");
        if (manifest.Description is not null) LinuxPackageFiles.ValidateLine(manifest.Description, "description");
        if (manifest.Maintainer is not null) LinuxPackageFiles.ValidateLine(manifest.Maintainer, "maintainer");
        if (manifest.Homepage is not null)
        {
            LinuxPackageFiles.ValidateLine(manifest.Homepage, "homepage");
            if (!Uri.TryCreate(manifest.Homepage, UriKind.Absolute, out var address) ||
                address.Scheme is not ("http" or "https") || address.UserInfo.Length != 0)
                throw new ArgumentException("Use an absolute HTTP or HTTPS URL without credentials for homepage.");
        }

        foreach (var (tag, values) in Relations(manifest))
            foreach (var value in values) LinuxPackageFiles.ValidateLine(value, tag);
    }

    private static IEnumerable<(string Tag, string[] Values)> Relations(Manifest manifest)
    {
        yield return ("Requires", ["gtk3", "webkit2gtk4.1", .. manifest.Depends ?? []]);
        yield return ("Recommends", manifest.Recommends ?? []);
        yield return ("Provides", manifest.Provides ?? []);
        yield return ("Conflicts", manifest.Conflicts ?? []);
        yield return ("Obsoletes", manifest.Obsoletes ?? []);
    }

    private static IEnumerable<string> Spec(Manifest manifest, string payload)
    {
        // RPM expands macros in spec fields and descriptions as well as scripts.
        // Treat manifest text as literal data.
        static string Literal(string value) => value.Replace("%", "%%", StringComparison.Ordinal);
        yield return $"Name: {manifest.Package}";
        yield return $"Version: {manifest.Version}";
        yield return $"Release: {manifest.Release}";
        yield return $"Summary: {Literal(manifest.Name)}";
        yield return $"License: {Literal(manifest.License)}";
        if (manifest.Epoch is { } epoch) yield return $"Epoch: {epoch.ToString(CultureInfo.InvariantCulture)}";
        if (manifest.Maintainer is not null) yield return $"Packager: {Literal(manifest.Maintainer)}";
        if (manifest.Homepage is not null) yield return $"URL: {Literal(manifest.Homepage)}";
        // In single-file publishes the runtime libraries are embedded. Use the same
        // declared dependencies for both publish modes, without advertising private libraries.
        yield return "AutoReqProv: no";
        foreach (var (tag, values) in Relations(manifest))
            foreach (var value in values.Distinct(StringComparer.Ordinal)) yield return $"{tag}: {Literal(value)}";
        yield return "";
        yield return "%description";
        yield return Literal(manifest.Description ?? manifest.Name);
        yield return "";
        yield return "%install";
        yield return "cp -a -- \"$SHARPITE_RPM_PAYLOAD/.\" \"$RPM_BUILD_ROOT/\"";
        yield return "";
        yield return "%files";
        yield return "%defattr(-,root,root,-)";
        yield return $"/usr/lib/{manifest.Package}";
        yield return $"/usr/bin/{manifest.Package}";
        yield return $"/usr/share/applications/{manifest.Package}.desktop";
        if (manifest.FileAssociations is { Length: > 0 }) yield return $"/usr/share/mime/packages/{manifest.Package}.xml";
        if (manifest.Icon is not null) yield return $"/usr/share/pixmaps/{manifest.Package}.png";
        foreach (var size in LinuxPackageFiles.IconSizes)
            if (File.Exists(Path.Combine(payload, "usr/share/icons/hicolor", $"{size}x{size}", "apps", manifest.Package + ".png")))
                yield return $"/usr/share/icons/hicolor/{size}x{size}/apps/{manifest.Package}.png";
    }
}
