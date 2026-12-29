using System.Diagnostics;
using System.Globalization;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Sharpite.Cli;

/// <summary>Produces a makepkg recipe and distributable archive from an existing Linux publish.</summary>
internal sealed class PacmanBundle(ProcessRunner processes)
{
    private static readonly LinuxPackageAssets AdditionalFiles = new("Arch package", "an Arch package",
        [".PKGINFO", ".BUILDINFO", ".MTREE", ".INSTALL", ".CHANGELOG"]);

    private sealed record Manifest(string Package, string Version, string Name, string Executable, string License,
        string? PackageName = null, string Release = "1", int? Epoch = null, string? Description = null, string? Homepage = null,
        string? Icon = null, string? SourceUrl = null, string? LicenseFile = null, string? InstallScript = null,
        string? Changelog = null, string? Maintainer = null,
        string[]? Depends = null, string[]? OptDepends = null, string[]? Provides = null, string[]? Conflicts = null,
        string[]? Replaces = null, string[]? Schemes = null, string[]? MimeTypes = null, FileAssociation[]? FileAssociations = null,
        Dictionary<string, string?>? Files = null);

    internal async Task<int> BuildAsync(string input, string manifestPath, string? output, bool recipeOnly, CancellationToken token)
    {
        if (!OperatingSystem.IsLinux()) throw new PlatformNotSupportedException("Arch packaging requires Linux and makepkg.");
        var makepkg = processes.FindTool("makepkg") ?? throw new FileNotFoundException("Add makepkg from Arch's pacman package to PATH.");
        var tar = processes.FindTool("bsdtar") ?? throw new FileNotFoundException("Add bsdtar from Arch's libarchive package to PATH.");
        var manifest = JsonSerializer.Deserialize<Manifest>(File.ReadAllText(manifestPath), BundleFiles.ManifestJson)
            ?? throw new InvalidDataException("Expected an Arch package manifest object.");
        var packageName = manifest.PackageName ?? $"{manifest.Package}-bin";
        Validate(manifest, packageName);
        var application = new LinuxApplicationFiles(manifest.Package, manifest.Name, manifest.Executable,
            manifest.Icon, manifest.Schemes, manifest.MimeTypes, manifest.FileAssociations);
        application.Validate();
        var source = Path.GetFullPath(input);
        var architecture = LinuxPackageFiles.ReadPublishArchitecture(source, manifest.Executable) == LinuxPackageArchitecture.X64
            ? "x86_64" : "aarch64";
        string prefix = $"{packageName}-{manifest.Version}-{manifest.Release}-{architecture}";
        string archiveName = prefix + ".tar.gz";
        var requested = Path.TrimEndingDirectorySeparator(Path.GetFullPath(output ?? prefix));
        var parent = BundleFiles.ResolveDirectory(Path.GetDirectoryName(requested) ?? throw new ArgumentException("Choose a new output directory."));
        var destination = Path.Combine(parent, Path.GetFileName(requested));
        BundleFiles.RequireOutside(BundleFiles.ResolveDirectory(source), destination);
        if (Path.Exists(destination)) throw new IOException($"Package output already exists at '{destination}'.");
        Directory.CreateDirectory(parent);

        var config = Path.GetDirectoryName(Path.GetFullPath(manifestPath))!;
        var pending = Path.Combine(parent, $".sharpite-{Guid.NewGuid():N}");
        var work = Directory.CreateTempSubdirectory("sharpite-pacman-");
        try
        {
            var payload = Path.Combine(work.FullName, "payload");
            LinuxPackageFiles.Stage(payload, source, config, application, token);
            if (manifest.LicenseFile is { } license)
                CopyMetadata(config, license, Path.Combine(payload, "usr/share/licenses", packageName, "LICENSE"));
            AdditionalFiles.Stage(payload, config, manifest.Files, token);
            LinuxPackageFiles.NormalizeDirectoryModes(payload);

            Directory.CreateDirectory(pending);
            if (manifest.InstallScript is { } install)
                CopyMetadata(config, install, Path.Combine(pending, packageName + ".install"));
            if (manifest.Changelog is { } changelog)
                CopyMetadata(config, changelog, Path.Combine(pending, packageName + ".changelog"));

            var archive = Path.Combine(pending, archiveName);
            // The archive goes in a public release. Keep build-user names and filesystem attributes out of it.
            var pack = new ProcessStartInfo(tar,
                ["-czf", archive, "--format", "pax", "--uid", "0", "--gid", "0", "--uname", "root", "--gname", "root",
                    "--no-acls", "--no-xattrs", "--no-fflags", "-C", work.FullName, "payload"]);
            int archiveStatus = await processes.RunAsync(pack, token);
            if (archiveStatus != 0) return archiveStatus;
            await using (var file = File.OpenRead(archive))
            {
                var checksum = Convert.ToHexStringLower(await SHA256.HashDataAsync(file, token));
                LinuxPackageFiles.WriteMetadata(Path.Combine(pending, "PKGBUILD"), Recipe(manifest, packageName, architecture, archiveName, checksum));
            }

            var packageDirectory = Directory.CreateDirectory(Path.Combine(work.FullName, "packages")).FullName;
            var srcInfo = StartInfo(makepkg, pending, work.FullName, packageDirectory, ["--printsrcinfo"]);
            srcInfo.RedirectStandardOutput = true;
            using (var child = processes.Start(srcInfo))
            {
                var outputTask = child.StandardOutput.ReadToEndAsync(token);
                var status = await child.SafeHandle.WaitForExitOrKillOnCancellationAsync(token);
                token.ThrowIfCancellationRequested();
                var info = await outputTask;
                if (status.ExitCode != 0) return status.ExitCode;
                if (string.IsNullOrWhiteSpace(info)) throw new IOException("makepkg did not generate recipe metadata.");
                await File.WriteAllTextAsync(Path.Combine(pending, ".SRCINFO"), info, token);
            }
            if (!recipeOnly)
            {
                // This recipe only copies a prebuilt payload. Runtime dependencies remain in the package metadata.
                var build = StartInfo(makepkg, pending, work.FullName, packageDirectory, ["--nodeps", "--nosign", "--noconfirm"]);
                int status = await processes.RunAsync(build, token);
                if (status != 0) return status;
                if (Directory.GetFiles(packageDirectory, "*.pkg.tar*") is not [var package])
                    throw new IOException("makepkg did not produce exactly one Arch package.");
                await using var from = File.OpenRead(package);
                await using var to = new FileStream(Path.Combine(pending, Path.GetFileName(package)), FileMode.CreateNew, FileAccess.Write);
                await from.CopyToAsync(to, token);
            }

            token.ThrowIfCancellationRequested();
            Directory.Move(pending, destination);
            Console.WriteLine(destination);
            return 0;
        }
        finally
        {
            if (Directory.Exists(pending)) Directory.Delete(pending, recursive: true);
            work.Delete(recursive: true);
        }
    }

    private static ProcessStartInfo StartInfo(string makepkg, string recipe, string work, string packageDirectory, string[] arguments)
    {
        var start = new ProcessStartInfo(makepkg, arguments) { WorkingDirectory = recipe };
        start.Environment["BUILDDIR"] = work;
        start.Environment["SRCDEST"] = recipe;
        start.Environment["PKGDEST"] = packageDirectory;
        start.Environment["LOGDEST"] = work;
        start.Environment["SRCPKGDEST"] = work;
        return start;
    }

    [SupportedOSPlatform("linux")]
    private static void CopyMetadata(string config, string input, string output)
    {
        var source = Path.GetFullPath(input, config);
        if ((File.GetAttributes(source) & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0)
            throw new InvalidDataException($"Expected a regular package metadata file at '{source}'.");
        Directory.CreateDirectory(Path.GetDirectoryName(output)!);
        File.Copy(source, output);
        // Public distributable archive uses 0644; only the owner can write.
        File.SetUnixFileMode(output, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.OtherRead); // sonda-ignore: cs/world-permissions
    }

    private static void Validate(Manifest manifest, string packageName)
    {
        const string namePattern = @"\A[a-z0-9][a-z0-9@._+-]*\z";
        if (!Regex.IsMatch(manifest.Package, namePattern, RegexOptions.NonBacktracking) || !Regex.IsMatch(packageName, namePattern, RegexOptions.NonBacktracking))
            throw new ArgumentException("Use lowercase Arch package names without spaces or path separators.");
        if (!Regex.IsMatch(manifest.Version, @"\A[0-9A-Za-z][0-9A-Za-z.+_]*\z", RegexOptions.NonBacktracking) ||
            !Regex.IsMatch(manifest.Release, @"\A[1-9][0-9]*(?:\.[0-9]+)?\z", RegexOptions.NonBacktracking))
            throw new ArgumentException("Use an Arch version without hyphens and a positive release number.");
        if (manifest.Epoch is < 0) throw new ArgumentOutOfRangeException(nameof(manifest.Epoch));
        LinuxPackageFiles.ValidateLine(manifest.License, "license");
        if (manifest.Description is not null) LinuxPackageFiles.ValidateLine(manifest.Description, "description");
        if (manifest.Maintainer is not null) LinuxPackageFiles.ValidateLine(manifest.Maintainer, "maintainer");
        if (manifest.Homepage is not null) ValidateUrl(manifest.Homepage, "homepage", requireHttps: false);
        if (manifest.SourceUrl is not null) ValidateUrl(manifest.SourceUrl, "sourceUrl", requireHttps: true);
        foreach (var (field, values) in Relations(manifest))
            foreach (var value in values) LinuxPackageFiles.ValidateLine(value, field);
    }

    private static void ValidateUrl(string value, string field, bool requireHttps)
    {
        LinuxPackageFiles.ValidateLine(value, field);
        if (!Uri.TryCreate(value, UriKind.Absolute, out var address) || address.UserInfo.Length != 0 ||
            address.Scheme is not ("http" or "https") ||
            requireHttps && (address.Scheme != "https" || address.Query.Length != 0 || address.Fragment.Length != 0))
            throw new ArgumentException($"Use a public {(requireHttps ? "HTTPS archive URL without a query or fragment" : "HTTP or HTTPS URL")} for {field}.");
    }

    private static IEnumerable<(string Field, string[] Values)> Relations(Manifest manifest)
    {
        yield return ("depends", ["gtk3", "webkit2gtk-4.1", .. manifest.Depends ?? []]);
        yield return ("optdepends", manifest.OptDepends ?? []);
        yield return ("provides", manifest.Provides ?? []);
        yield return ("conflicts", manifest.Conflicts ?? []);
        yield return ("replaces", manifest.Replaces ?? []);
    }

    private static IEnumerable<string> Recipe(Manifest manifest, string packageName, string architecture, string archiveName, string checksum)
    {
        static string Literal(string value) => "'" + value.Replace("'", "'\\''", StringComparison.Ordinal) + "'";
        if (manifest.Maintainer is not null) yield return $"# Maintainer: {manifest.Maintainer}";
        yield return $"pkgname={Literal(packageName)}";
        yield return $"pkgver={Literal(manifest.Version)}";
        yield return $"pkgrel={Literal(manifest.Release)}";
        if (manifest.Epoch is { } epoch) yield return $"epoch={epoch.ToString(CultureInfo.InvariantCulture)}";
        yield return $"pkgdesc={Literal(manifest.Description ?? manifest.Name)}";
        yield return $"arch=({Literal(architecture)})";
        if (manifest.Homepage is not null) yield return $"url={Literal(manifest.Homepage)}";
        yield return $"license=({Literal(manifest.License)})";
        foreach (var (field, values) in Relations(manifest))
            if (values.Length > 0) yield return $"{field}=({string.Join(' ', values.Distinct(StringComparer.Ordinal).Select(Literal))})";
        if (manifest.InstallScript is not null) yield return $"install={Literal(packageName + ".install")}";
        if (manifest.Changelog is not null) yield return $"changelog={Literal(packageName + ".changelog")}";
        var source = manifest.SourceUrl is { } url ? $"{archiveName}::{url}" : archiveName;
        yield return $"source=({Literal(source)})";
        yield return $"sha256sums=({Literal(checksum)})";
        // The publish may contain native sidecars and runtime files. Keep makepkg from rewriting the payload.
        yield return "options=('!strip' '!debug' 'libtool' 'staticlibs' '!purge' '!zipman' 'emptydirs')";
        yield return "";
        yield return "package() {";
        yield return "  cp -RP --preserve=mode,timestamps -- \"$srcdir/payload/.\" \"$pkgdir/\"";
        yield return "}";
    }
}
