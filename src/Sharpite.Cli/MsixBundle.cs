using System.Diagnostics;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;
using Microsoft.Win32.SafeHandles;

namespace Sharpite.Cli;

/// <summary>Packages an existing Windows publish through the Windows SDK.</summary>
internal sealed class MsixBundle(ProcessRunner processes)
{
    private const string ManifestName = "AppxManifest.xml";
    private static readonly XNamespace ManifestNamespace = "http://schemas.microsoft.com/appx/manifest/foundation/windows10";

    internal async Task<int> BuildAsync(string input, string? manifestPath, string? metadataPath, string? output, CancellationToken token)
    {
        if ((manifestPath is null) == (metadataPath is null))
            throw new ArgumentException("Choose exactly one of --manifest or --metadata to build an MSIX.");
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("MSIX packaging requires Windows and MakeAppx.");
        var source = BundleFiles.ResolveDirectory(Path.GetFullPath(input));
        if (!Directory.Exists(source)) throw new DirectoryNotFoundException($"Published app directory '{source}' was not found.");
        var authoring = ResolveAuthoringFile(manifestPath ?? metadataPath!, manifestPath is not null ? "AppX manifest" : "MSIX metadata");
        var staging = Directory.CreateTempSubdirectory("sharpite-msix-");
        try
        {
            var stagingRoot = BundleFiles.ResolveDirectory(staging.FullName);
            BundleFiles.RequireOutside(source, stagingRoot);
            List<string> files = [];
            WindowsInstallerFiles.CopyTree(source, stagingRoot, "", files, token);
            var indexed = files.ToDictionary(path => path, StringComparer.OrdinalIgnoreCase);
            var stagedManifest = manifestPath is not null
                ? StageManifest(source, stagingRoot, authoring, indexed)
                : StageGeneratedManifest(stagingRoot, authoring, indexed, token);
            var (name, version, architecture) = ValidateManifest(stagingRoot, stagedManifest, indexed);

            var requested = Path.GetFullPath(output ?? $"{name}-{version}-{architecture}.msix");
            if (!WindowsInstallerFiles.IsWindowsLeaf(Path.GetFileName(requested)))
                throw new ArgumentException("Choose a valid Windows filename for the MSIX output.");
            var parent = BundleFiles.ResolveDirectory(Path.GetDirectoryName(requested)!);
            var destination = BundleFiles.ResolveDestination(source, Path.Combine(parent, Path.GetFileName(requested)), ".msix");
            BundleFiles.RequireOutside(stagingRoot, destination);
            var makeAppx = FindMakeAppx();
            var pending = Path.Combine(parent, $".sharpite-{Guid.NewGuid():N}.msix");

            try
            {
                var command = new ProcessStartInfo(makeAppx, ["pack", "/no", "/h", "SHA256", "/d", stagingRoot, "/p", pending]);
                var status = await processes.RunAsync(command, token);
                if (status != 0) return status;
                VerifyPackage(pending);
                token.ThrowIfCancellationRequested();
                File.Move(pending, destination);
                Console.WriteLine(destination);
                return 0;
            }
            finally { File.Delete(pending); }
        }
        finally { staging.Delete(recursive: true); }
    }

    private static string ResolveAuthoringFile(string path, string kind)
    {
        var requested = Path.GetFullPath(path);
        var parent = Path.GetDirectoryName(requested) ?? throw new ArgumentException($"Choose a regular {kind} file.");
        var filename = Path.GetFileName(requested);
        if (!WindowsInstallerFiles.IsWindowsLeaf(filename))
            throw new ArgumentException($"Choose a valid Windows filename for the {kind}.");
        var manifest = Path.Combine(BundleFiles.ResolveDirectory(parent), filename);
        if ((File.GetAttributes(manifest) & (FileAttributes.Directory | FileAttributes.ReparsePoint | FileAttributes.Device)) != 0)
            throw new InvalidDataException($"The {kind} must be a regular file.");
        return manifest;
    }

    private static string StageManifest(string source, string staging, string manifest, Dictionary<string, string> files)
    {
        if (files.TryGetValue(ManifestName, out var existing))
        {
            var inputManifest = Path.Combine(source, existing);
            if (!manifest.Equals(inputManifest, StringComparison.Ordinal) &&
                (!manifest.Equals(inputManifest, StringComparison.OrdinalIgnoreCase) || !IsSameFile(manifest, inputManifest)))
                throw new InvalidDataException("The publish input already contains a different AppxManifest.xml.");
            return Path.Combine(staging, existing);
        }

        var stagedManifest = Path.Combine(staging, ManifestName);
        WindowsInstallerFiles.CopyFile(manifest, stagedManifest);
        return stagedManifest;
    }

    private static string StageGeneratedManifest(string staging, string authoring, Dictionary<string, string> files,
        CancellationToken token)
    {
        var metadata = MsixAuthoring.Read(authoring);
        var executable = ResolveExecutable(metadata.Executable, files);
        var architecture = WindowsInstallerFiles.ReadTarget(Path.Combine(staging, executable), isLibrary: false);
        return metadata.Stage(staging, authoring, executable, architecture, token);
    }

    private static bool IsSameFile(string left, string right)
    {
        // Case differences can identify a separate file in a case-sensitive directory.
        const int fileIdInfo = 18;
        using var leftHandle = File.OpenHandle(left, access: FileAccess.Read, share: FileShare.Read);
        using var rightHandle = File.OpenHandle(right, access: FileAccess.Read, share: FileShare.Read);
        var size = (uint)Marshal.SizeOf<FileIdentity>();
        return GetFileInformationByHandleEx(leftHandle, fileIdInfo, out var first, size) &&
            GetFileInformationByHandleEx(rightHandle, fileIdInfo, out var second, size) &&
            first.Volume == second.Volume && first.Low == second.Low && first.High == second.High;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FileIdentity
    {
        internal ulong Volume, Low, High;
    }

    [DllImport("kernel32.dll", ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandleEx(SafeFileHandle file, int informationClass, out FileIdentity data, uint size);

    private static (string Name, Version Version, string Architecture) ValidateManifest(string staging, string manifest,
        Dictionary<string, string> files)
    {
        using var stream = File.OpenRead(manifest);
        using var reader = XmlReader.Create(stream, new XmlReaderSettings
        {
            DtdProcessing = DtdProcessing.Prohibit,
            XmlResolver = null
        });
        var package = XDocument.Load(reader).Root;
        if (package?.Name != ManifestNamespace + "Package")
            throw new InvalidDataException("Use an AppxManifest.xml in the Windows 10 package manifest namespace.");

        var identity = package.Element(ManifestNamespace + "Identity");
        var name = (string?)identity?.Attribute("Name");
        if (name is null || !Regex.IsMatch(name, @"\A[A-Za-z0-9.-]{3,50}\z", RegexOptions.NonBacktracking))
            throw new InvalidDataException("Set a valid MSIX Identity Name.");
        var versionText = (string?)identity?.Attribute("Version");
        if (versionText is null || !versionText.All(c => char.IsAsciiDigit(c) || c == '.') ||
            !Version.TryParse(versionText, out var version) || version.Revision < 0 ||
            version.Major > ushort.MaxValue || version.Minor > ushort.MaxValue ||
            version.Build > ushort.MaxValue || version.Revision > ushort.MaxValue)
            throw new InvalidDataException("Set a four-part MSIX Identity Version with components from 0 to 65535.");
        var architecture = (string?)identity?.Attribute("ProcessorArchitecture");
        if (architecture is not ("x86" or "x64" or "arm64"))
            throw new InvalidDataException("Set MSIX Identity ProcessorArchitecture to x86, x64, or arm64.");

        var applications = package.Element(ManifestNamespace + "Applications")?.Elements(ManifestNamespace + "Application").ToArray();
        if (applications is null or [])
            throw new InvalidDataException("Declare at least one MSIX Application with a published executable.");

        var adapters = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "sharpite_native.dll" };
        foreach (var application in applications)
        {
            var executable = (string?)application.Attribute("Executable");
            var relative = ResolveExecutable(executable, files);
            if (WindowsInstallerFiles.ReadTarget(Path.Combine(staging, relative), isLibrary: false) != architecture)
                throw new InvalidDataException($"MSIX Identity ProcessorArchitecture does not match Application Executable '{executable}'.");
            adapters.Add(Path.Combine(Path.GetDirectoryName(relative)!, "sharpite_native.dll"));
        }

        foreach (var adapter in adapters)
            if (files.TryGetValue(adapter, out var relative) &&
                WindowsInstallerFiles.ReadTarget(Path.Combine(staging, relative), isLibrary: true) != architecture)
                throw new InvalidDataException("The Sharpite adapter and MSIX Identity ProcessorArchitecture must match.");
        return (name, version, architecture);
    }

    private static string ResolveExecutable(string? executable, Dictionary<string, string> files)
    {
        var segments = executable?.Split('\\', '/');
        if (segments is null || !segments.All(WindowsInstallerFiles.IsWindowsLeaf) ||
            !segments[^1].EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Set each MSIX Application Executable to a publish-relative Windows executable path.");
        if (!files.TryGetValue(Path.Combine(segments), out var relative))
            throw new FileNotFoundException($"Published MSIX Application Executable '{executable}' was not found.");
        return relative;
    }

    private string FindMakeAppx()
    {
        if (processes.FindTool("makeappx") is { } path) return path;
        var programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);
        if (programFiles.Length == 0) programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        var host = RuntimeInformation.ProcessArchitecture switch
        {
            Architecture.X86 => "x86",
            Architecture.X64 => "x64",
            Architecture.Arm64 => "arm64",
            _ => null
        };
        if (programFiles.Length != 0 && host is not null)
        {
            var sdk = Path.Combine(programFiles, "Windows Kits", "10", "bin");
            if (Directory.Exists(sdk))
            {
                var versions = Directory.EnumerateDirectories(sdk, "10.*")
                    .Select(directory => (Directory: directory,
                        Version: Version.TryParse(Path.GetFileName(directory), out var version) ? version : null))
                    .Where(item => item.Version is not null)
                    .OrderByDescending(item => item.Version)
                    .Select(item => item.Directory);
                foreach (var directory in versions.Append(sdk))
                {
                    var tool = Path.Combine(directory, host, "makeappx.exe");
                    if (File.Exists(tool)) return tool;
                }
            }
        }
        throw new FileNotFoundException("Install MakeAppx.exe from the Windows SDK or add it to PATH.");
    }

    private static void VerifyPackage(string path)
    {
        using var archive = ZipFile.OpenRead(path);
        if (archive.GetEntry(ManifestName) is not { Length: > 0 } ||
            archive.GetEntry("AppxBlockMap.xml") is not { Length: > 0 } ||
            archive.GetEntry("AppxSignature.p7x") is not null)
            throw new InvalidDataException("MakeAppx did not produce the expected unsigned MSIX archive.");
    }
}
