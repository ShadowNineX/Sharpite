using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Sharpite.Cli;

/// <summary>Deploys a native Linux publish and its system webview into a type 2 AppImage.</summary>
internal sealed class AppImageBundle(ProcessRunner processes)
{
    private const string WebKit = "webkit2gtk-4.1";
    private const string WebKitLibrary = "libwebkit2gtk-4.1.so.0";
    private static readonly LinuxPackageAssets AdditionalFiles = new("AppImage", "an AppDir");
    private const UnixFileMode Executable = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute |
        // Public executable package output is 0755, not writable by other users.
        UnixFileMode.GroupRead | UnixFileMode.GroupExecute | UnixFileMode.OtherRead | UnixFileMode.OtherExecute; // sonda-ignore: cs/world-permissions

    private sealed record Manifest(string Package, string Version, string Name, string Executable, string Icon,
        string[]? Schemes = null, string[]? MimeTypes = null, FileAssociation[]? FileAssociations = null,
        string[]? Libraries = null, bool BundleMediaFramework = false, Dictionary<string, string?>? Files = null);

    internal async Task<int> BuildAsync(string input, string manifestPath, string runtime, string? output,
        CancellationToken token)
    {
        if (!OperatingSystem.IsLinux()) throw new PlatformNotSupportedException("AppImage packaging requires Linux.");
        var manifest = JsonSerializer.Deserialize<Manifest>(File.ReadAllText(manifestPath), BundleFiles.ManifestJson)
            ?? throw new InvalidDataException("Expected an AppImage manifest object.");
        if (!Regex.IsMatch(manifest.Package, @"\A[a-z0-9][a-z0-9._-]*\z", RegexOptions.NonBacktracking))
            throw new ArgumentException("Use a package ID with lowercase letters, digits, dots, underscores or hyphens.");
        if (!Regex.IsMatch(manifest.Version, @"\A[0-9][A-Za-z0-9.+~-]*\z", RegexOptions.NonBacktracking))
            throw new ArgumentException("Use a version beginning with a digit without spaces or path separators.");
        ArgumentException.ThrowIfNullOrWhiteSpace(manifest.Icon);
        var application = new LinuxApplicationFiles(manifest.Package, manifest.Name, manifest.Executable,
            manifest.Icon, manifest.Schemes, manifest.MimeTypes, manifest.FileAssociations);
        application.Validate();
        var source = Path.GetFullPath(input);
        var architecture = LinuxPackageFiles.ReadPublishArchitecture(source, manifest.Executable);
        string buildArch = architecture switch
        {
            LinuxPackageArchitecture.X64 when RuntimeInformation.ProcessArchitecture == Architecture.X64 => "x86_64",
            LinuxPackageArchitecture.Arm64 when RuntimeInformation.ProcessArchitecture == Architecture.Arm64 => "aarch64",
            _ => throw new PlatformNotSupportedException("Build an AppImage on a Linux host matching the publish architecture.")
        };
        var runtimePath = Path.GetFullPath(runtime);
        VerifyImage(runtimePath, architecture);
        var destination = BundleFiles.ResolveDestination(source,
            output ?? $"{manifest.Package}-{manifest.Version}-{buildArch}.AppImage", ".AppImage");
        var deploy = RequireTool("linuxdeploy", buildArch);
        var imageTool = RequireTool("appimagetool", buildArch);
        var adapter = Path.Combine(source, "libsharpite_native.so");
        if (!File.Exists(adapter)) throw new FileNotFoundException("Publish with the Linux Sharpite webview adapter.", adapter);
        var config = Path.GetDirectoryName(Path.GetFullPath(manifestPath))!;
        var pending = Path.Combine(Path.GetDirectoryName(destination)!, $".sharpite-{Guid.NewGuid():N}.AppImage");
        var staging = Directory.CreateTempSubdirectory("sharpite-appimage-");
        try
        {
            var root = Path.Combine(staging.FullName, "AppDir");
            var status = await StageDependencies(root, deploy, adapter, manifest, config, token);
            if (status != 0) return status;
            // linuxdeploy can rewrite ELF binaries. Stage the original .NET publish after it has finished.
            LinuxPackageFiles.Stage(root, source, config, application, token, relocatable: true);
            CreateLauncher(root, manifest);
            AdditionalFiles.Stage(root, config, manifest.Files, token);
            LinuxPackageFiles.NormalizeDirectoryModes(root);
            var image = new ProcessStartInfo(imageTool, ["--runtime-file", runtimePath, root, pending]);
            image.Environment["ARCH"] = buildArch;
            image.Environment["VERSION"] = manifest.Version;
            image.Environment["APPIMAGE_EXTRACT_AND_RUN"] = "1";
            status = await processes.RunAsync(image, token);
            if (status != 0) return status;
            token.ThrowIfCancellationRequested();
            VerifyImage(pending, architecture);
            File.SetUnixFileMode(pending, Executable);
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

    private string RequireTool(string name, string architecture) => processes.FindTool(name) ??
        processes.FindTool($"{name}-{architecture}.AppImage") ??
        throw new FileNotFoundException($"Add {name} or {name}-{architecture}.AppImage to PATH.");

    private static void VerifyImage(string path, LinuxPackageArchitecture expected)
    {
        if (LinuxPackageFiles.ReadArchitecture(path) != expected)
            throw new InvalidDataException($"'{path}' does not match the publish architecture.");
        using var file = File.OpenRead(path);
        file.Position = 8;
        Span<byte> marker = stackalloc byte[3];
        file.ReadExactly(marker);
        if (!marker.SequenceEqual("AI\u0002"u8)) throw new InvalidDataException($"'{path}' is not an AppImage type 2 runtime or image.");
    }

    [SupportedOSPlatform("linux")]
    private async Task<int> StageDependencies(string root, string deploy, string adapter, Manifest manifest,
        string config, CancellationToken token)
    {
        var webKitLibraries = await PkgDirectory(WebKit, "libdir", token);
        var webKitProcesses = Path.Combine(webKitLibraries, WebKit);
        if (!Directory.Exists(webKitProcesses))
            webKitProcesses = Path.Combine(await PkgDirectory(WebKit, "prefix", token), "libexec", WebKit);
        var helpers = Directory.CreateDirectory(Path.Combine(root, "usr/libexec/webkit")).FullName;
        foreach (var name in new[] { "WebKitWebProcess", "WebKitNetworkProcess", "WebKitGPUProcess" })
        {
            var original = Path.Combine(webKitProcesses, name);
            if (name == "WebKitGPUProcess" && !File.Exists(original)) continue;
            File.Copy(original, Path.Combine(helpers, name));
            File.SetUnixFileMode(Path.Combine(helpers, name), Executable);
        }
        var injected = Directory.CreateDirectory(Path.Combine(helpers, "injected-bundle")).FullName;
        const string injectedLibrary = "injected-bundle/libwebkit2gtkinjectedbundle.so";
        var originalBundle = Path.Combine(webKitLibraries, WebKit, injectedLibrary);
        if (!File.Exists(originalBundle)) originalBundle = Path.Combine(webKitProcesses, injectedLibrary);
        File.Copy(originalBundle, Path.Combine(injected, Path.GetFileName(injectedLibrary)));
        var schemas = Directory.CreateDirectory(Path.Combine(root, "usr/share/glib-2.0/schemas")).FullName;
        File.Copy(Path.Combine(await PkgDirectory("gio-2.0", "schemasdir", token), "gschemas.compiled"),
            Path.Combine(schemas, "gschemas.compiled"));

        var deployArgs = new List<string> { "--appdir", root, "--verbosity", "2", "--library", adapter, "--deploy-deps-only", helpers };
        // These are dynamically loaded by the .NET runtime and are invisible to ELF dependency scanning.
        foreach (var name in new[] { "libssl.so.3", "libcrypto.so.3", "libgssapi_krb5.so.2" })
        {
            var library = Path.Combine(webKitLibraries, name);
            if (File.Exists(library)) deployArgs.AddRange(["--library", library]);
        }
        foreach (var library in manifest.Libraries ?? [])
            deployArgs.AddRange(["--library", Path.GetFullPath(library, config)]);
        var gioModules = await PkgDirectory("gio-2.0", "giomoduledir", token);
        if (Directory.Exists(gioModules))
        {
            var modules = Directory.CreateDirectory(Path.Combine(root, "usr/lib/gio/modules")).FullName;
            foreach (var module in Directory.EnumerateFiles(gioModules, "*.so")) File.Copy(module, Path.Combine(modules, Path.GetFileName(module)));
            var cache = Path.Combine(gioModules, "giomodule.cache");
            if (File.Exists(cache)) File.Copy(cache, Path.Combine(modules, "giomodule.cache"));
            deployArgs.AddRange(["--deploy-deps-only", modules]);
        }
        if (manifest.BundleMediaFramework)
        {
            var media = Directory.CreateDirectory(Path.Combine(root, "usr/lib/gstreamer-1.0")).FullName;
            var modules = await PkgDirectory("gstreamer-1.0", "pluginsdir", token);
            var plugins = Directory.EnumerateFiles(modules, "*.so").ToArray();
            if (plugins.Length == 0) throw new InvalidDataException("No GStreamer plugins were found in the build host's plugin directory.");
            foreach (var module in plugins) File.Copy(module, Path.Combine(media, Path.GetFileName(module)));
            var scannerDirectory = await OptionalPkgDirectory("gstreamer-1.0", "pluginscannerdir", token);
            var libdir = await PkgDirectory("gstreamer-1.0", "libdir", token);
            var scanner = new[] { scannerDirectory, Path.Combine(libdir, "gstreamer1.0/gstreamer-1.0"), modules,
                "/usr/libexec/gstreamer-1.0" }
                .Where(directory => directory is not null)
                .Select(directory => Path.Combine(directory!, "gst-plugin-scanner"))
                .FirstOrDefault(File.Exists) ?? throw new FileNotFoundException("Could not find the GStreamer plugin scanner.");
            File.Copy(scanner, Path.Combine(helpers, "gst-plugin-scanner"));
            File.SetUnixFileMode(Path.Combine(helpers, "gst-plugin-scanner"), Executable);
            deployArgs.AddRange(["--deploy-deps-only", media]);
        }
        var deployment = new ProcessStartInfo(deploy, deployArgs);
        deployment.Environment["NO_STRIP"] = "1";
        deployment.Environment["APPIMAGE_EXTRACT_AND_RUN"] = "1";
        var status = await processes.RunAsync(deployment, token);
        if (status != 0) return status;
        File.Delete(Path.Combine(root, "usr/lib/libsharpite_native.so"));

        // Distribution WebKit builds use a compiled helper directory. An empty directory lets the launcher
        // resolve the packaged helpers through PATH without depending on the application's working directory.
        var webKit = File.ResolveLinkTarget(Path.Combine(root, "usr/lib", WebKitLibrary), returnFinalTarget: true)?.FullName ??
            Path.Combine(root, "usr/lib", WebKitLibrary);
        var relative = Path.GetRelativePath(root, webKit);
        if (Path.IsPathRooted(relative) || relative == ".." || relative.StartsWith("../", StringComparison.Ordinal))
            throw new InvalidDataException("linuxdeploy linked the WebKit library outside the staged AppDir.");
        var contents = await File.ReadAllBytesAsync(webKit, token);
        ClearCompiledDirectory(contents, webKitProcesses);
        await File.WriteAllBytesAsync(webKit, contents, token);
        return 0;
    }

    private async Task<string> PkgDirectory(string package, string variable, CancellationToken token)
        => await OptionalPkgDirectory(package, variable, token) ??
            throw new DirectoryNotFoundException($"pkg-config did not find {variable} for {package}. Install its Linux development package.");

    private async Task<string?> OptionalPkgDirectory(string package, string variable, CancellationToken token)
    {
        var pkg = processes.FindTool("pkg-config") ?? throw new FileNotFoundException("Add pkg-config to PATH.");
        using var child = processes.Start(new ProcessStartInfo(pkg, [$"--variable={variable}", package]) { RedirectStandardOutput = true });
        var read = child.StandardOutput.ReadToEndAsync(token);
        var status = await child.SafeHandle.WaitForExitOrKillOnCancellationAsync(token);
        token.ThrowIfCancellationRequested();
        var path = (await read).Trim();
        return status.ExitCode == 0 && Path.IsPathFullyQualified(path) && Directory.Exists(path) ? path : null;
    }

    private static void ClearCompiledDirectory(byte[] contents, string original)
    {
        var source = Encoding.UTF8.GetBytes(original + '\0');
        int index = contents.AsSpan().IndexOf(source);
        if (index < 0)
            throw new InvalidDataException($"Could not relocate the WebKit directory '{original}'.");
        do
        {
            contents.AsSpan(index, source.Length).Clear();
            int offset = index + source.Length;
            int next = contents.AsSpan(offset).IndexOf(source);
            index = next < 0 ? -1 : offset + next;
        } while (index >= 0);
    }

    [SupportedOSPlatform("linux")]
    private static void CreateLauncher(string root, Manifest manifest)
    {
        File.CreateSymbolicLink(Path.Combine(root, manifest.Package + ".desktop"), $"usr/share/applications/{manifest.Package}.desktop");
        File.CreateSymbolicLink(Path.Combine(root, manifest.Package + ".png"), $"usr/share/pixmaps/{manifest.Package}.png");
        File.CreateSymbolicLink(Path.Combine(root, ".DirIcon"), manifest.Package + ".png");
        var script = $$"""
            #!/bin/sh
            root=$(CDPATH= cd -- "$(dirname -- "$0")" && pwd -P) || exit 1
            export PATH="$root/usr/libexec/webkit:$PATH"
            export LD_LIBRARY_PATH="$root/usr/lib:$root/usr/libexec/webkit${LD_LIBRARY_PATH:+:$LD_LIBRARY_PATH}"
            export WEBKIT_INJECTED_BUNDLE_PATH="$root/usr/libexec/webkit/injected-bundle"
            export XDG_DATA_DIRS="$root/usr/share:${XDG_DATA_DIRS:-/usr/local/share:/usr/share}"
            if [ -d "$root/usr/lib/gio/modules" ]; then
                export GIO_MODULE_DIR="$root/usr/lib/gio/modules"
            fi
            if [ -d "$root/usr/lib/gstreamer-1.0" ]; then
                export GST_PLUGIN_SYSTEM_PATH_1_0="$root/usr/lib/gstreamer-1.0"
                export GST_PLUGIN_SCANNER_1_0="$root/usr/libexec/webkit/gst-plugin-scanner"
            fi
            exec "$root/usr/lib/{{manifest.Package}}/{{manifest.Executable}}" "$@"
            """;
        var appRun = Path.Combine(root, "AppRun");
        File.WriteAllText(appRun, script.ReplaceLineEndings("\n") + "\n");
        File.SetUnixFileMode(appRun, Executable);
    }
}
