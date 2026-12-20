using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Xml;
using System.Xml.Linq;

namespace Sharpite;

[SupportedOSPlatform("macos")]
internal sealed class MacBundleUpdate(
    string installedPath, string stagedPath, string staging, FileStream lease, MacUpdateNative.CfHandle requirement,
    MacUpdateBundleInfo original, MacUpdateBundleInfo replacement) : IDisposable
{
    private bool installed, accepted;
    internal string BackupPath => stagedPath;
    internal string LaunchExecutable => Path.Combine(installedPath, "Contents", "MacOS", replacement.Executable);

    internal static string? Locate(string? executable)
    {
        if (executable is null || Path.GetDirectoryName(executable) is not { } commands ||
            Path.GetFileName(commands) != "MacOS" || Path.GetDirectoryName(commands) is not { } contents ||
            Path.GetFileName(contents) != "Contents" || Path.GetDirectoryName(contents) is not { } bundle ||
            !bundle.EndsWith(".app", StringComparison.OrdinalIgnoreCase) || new DirectoryInfo(bundle).LinkTarget is not null)
            return null;
        return bundle;
    }

    internal static string? Target => RuntimeInformation.ProcessArchitecture switch
    {
        Architecture.X64 => "osx-x64-app",
        Architecture.Arm64 => "osx-arm64-app",
        _ => null
    };

    internal static async Task<MacBundleUpdate> StageAsync(string installedPath, AppInfo app, AppUpdate release,
        IProgress<long>? progress, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var appDirectory = Directory.CreateDirectory(SettingsStore.AppDirectory(app.Id)).FullName;
        var lease = new FileStream(Path.Combine(appDirectory, "macos-update.lock"), FileMode.OpenOrCreate,
            FileAccess.ReadWrite, FileShare.None);
        MacUpdateNative.CfHandle? requirement = null;
        string? staging = null;
        try
        {
            var original = await MacUpdateBundleInfo.ReadAsync(installedPath, token).ConfigureAwait(false);
            original.RequireRelease(app.Id, app.Version);
            var executable = Path.Combine(installedPath, "Contents", "MacOS", original.Executable);
            if (executable != Environment.ProcessPath)
                throw new IOException("The installed macOS bundle executable changed since launch.");
            requirement = MacUpdateNative.ReadRequirement(installedPath);

            var parent = Path.GetDirectoryName(installedPath)!;
            var pending = Path.Combine(parent, $".sharpite-update-{Guid.NewGuid():N}");
            Directory.CreateDirectory(pending, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            staging = pending;
            var file = Path.Combine(staging, "release.tar.gz");
            await release.Updater.DownloadAsync(release, file, progress, token).ConfigureAwait(false);
            string stagedPath;
            await using (var stream = File.OpenRead(file))
            {
                stagedPath = await MacUpdateArchive.ExtractAsync(stream, staging, token).ConfigureAwait(false);
            }
            File.Delete(file);

            var replacement = await MacUpdateBundleInfo.ReadAsync(stagedPath, token).ConfigureAwait(false);
            replacement.RequireRelease(app.Id, release.Version);
            var image = Path.Combine(stagedPath, "Contents", "MacOS", replacement.Executable);
            var slices = MacMachO.Read(image);
            var cpu = RuntimeInformation.ProcessArchitecture == Architecture.Arm64 ? MacMachO.Arm64 : MacMachO.X64;
            if (!slices.TryGetValue(cpu, out var minimum) || !OperatingSystem.IsMacOSVersionAtLeast(minimum.Major, minimum.Minor, minimum.Build))
                throw new InvalidDataException("The update bundle cannot run on this macOS version and architecture.");
            MacUpdateNative.Verify(stagedPath, requirement);
            await AssessDistributionAsync(stagedPath, token).ConfigureAwait(false);
            return new(installedPath, stagedPath, staging, lease, requirement, original, replacement);
        }
        catch
        {
            requirement?.Dispose();
            lease.Dispose();
            if (staging is not null) Directory.Delete(staging, recursive: true);
            throw;
        }
    }

    internal void Commit()
    {
        RequireBundle(installedPath, original);
        RequireBundle(stagedPath, replacement);
        MacUpdateNative.Verify(installedPath, requirement);
        MacUpdateNative.Verify(stagedPath, requirement);
        MacUpdateNative.Swap(installedPath, stagedPath);
        installed = true;
    }

    internal void Relaunch(ProcessStartInfo start, string appId, string version)
    {
        var oldExecutable = start.FileName;
        start.FileName = LaunchExecutable;
        UpdateReadiness.Relaunch(start, appId, version, () =>
        {
            Restore();
            start.FileName = oldExecutable;
        });
        accepted = true;
    }

    private void Restore()
    {
        if (!installed || accepted) return;
        RequireBundle(installedPath, replacement);
        RequireBundle(stagedPath, original);
        MacUpdateNative.Verify(stagedPath, requirement);
        MacUpdateNative.Swap(installedPath, stagedPath);
        installed = false;
    }

    private static void RequireBundle(string path, MacUpdateBundleInfo expected)
    {
        var actual = MacUpdateBundleInfo.ReadAsync(path, CancellationToken.None).GetAwaiter().GetResult();
        if (expected != actual) throw new IOException($"The update bundle at '{path}' changed during installation.");
    }

    private static async Task AssessDistributionAsync(string bundle, CancellationToken token)
    {
        const string policy = "/usr/bin/syspolicy_check";
        if (OperatingSystem.IsMacOSVersionAtLeast(14))
            await MacSystemTool.RunAsync(policy, ["distribution", bundle], token).ConfigureAwait(false);
        else
            await MacSystemTool.RunAsync("/usr/sbin/spctl", ["--assess", "--type", "execute", "--ignore-cache", bundle], token)
                .ConfigureAwait(false);
    }

    public void Dispose()
    {
        try
        {
            Restore();
            if (!accepted) Directory.Delete(staging, recursive: true);
        }
        finally
        {
            requirement.Dispose();
            lease.Dispose();
        }
    }
}

internal sealed record MacUpdateBundleInfo(string Id, string Version, string Executable)
{
    internal static async Task<MacUpdateBundleInfo> ReadAsync(string bundle, CancellationToken token)
    {
        var contents = Path.Combine(bundle, "Contents");
        var commands = Path.Combine(contents, "MacOS");
        var manifest = new FileInfo(Path.Combine(contents, "Info.plist"));
        if (new DirectoryInfo(bundle).LinkTarget is not null || new DirectoryInfo(contents).LinkTarget is not null ||
            new DirectoryInfo(commands).LinkTarget is not null || manifest.LinkTarget is not null ||
            !manifest.Exists || manifest.Length > 1024 * 1024)
            throw new InvalidDataException("Expected a macOS application bundle with a regular Info.plist.");

        var text = await File.ReadAllTextAsync(manifest.FullName, token).ConfigureAwait(false);
        if (text.StartsWith("bplist00", StringComparison.Ordinal))
        {
            if (!OperatingSystem.IsMacOS()) throw new InvalidDataException("Binary property lists require macOS.");
            text = await MacSystemTool.RunAsync("/usr/bin/plutil", ["-convert", "xml1", "-o", "-", "--", manifest.FullName], token)
                .ConfigureAwait(false);
        }
        var info = Parse(text);
        var executable = new FileInfo(Path.Combine(commands, info.Executable));
        if (!executable.Exists || executable.LinkTarget is not null)
            throw new InvalidDataException("The macOS bundle's declared executable is unavailable.");
        return info;
    }

    internal static MacUpdateBundleInfo Parse(string plist)
    {
        using var text = new StringReader(plist);
        using var reader = XmlReader.Create(text, new XmlReaderSettings
        {
            DtdProcessing = DtdProcessing.Ignore,
            XmlResolver = null,
            MaxCharactersInDocument = 4 * 1024 * 1024
        });
        var root = XDocument.Load(reader).Root;
        var items = root?.Name == "plist" && root.Elements().ToArray() is [var dictionary] && dictionary.Name == "dict"
            ? dictionary.Elements().ToArray() : null;
        if (items is null || items.Length % 2 != 0) throw new InvalidDataException("Invalid macOS Info.plist dictionary.");
        var keys = new Dictionary<string, XElement>(StringComparer.Ordinal);
        for (var index = 0; index < items.Length; index += 2)
        {
            if (items[index].Name != "key" || !keys.TryAdd(items[index].Value, items[index + 1]))
                throw new InvalidDataException("Invalid or duplicate macOS Info.plist key.");
        }
        var id = Required("CFBundleIdentifier");
        var version = Required("CFBundleShortVersionString");
        var executable = Required("CFBundleExecutable");
        if (Required("CFBundlePackageType") != "APPL" || !UpdateManifest.ValidId(id) ||
            !UpdateManifest.ValidId(executable) || !char.IsAsciiLetterOrDigit(executable[0]))
            throw new InvalidDataException("Invalid macOS bundle ID, package type or executable.");
        return new(id, version, executable);

        string Required(string name) => keys.TryGetValue(name, out var value) && value.Name == "string" && !value.HasElements
            ? value.Value : throw new InvalidDataException($"Missing or invalid {name} in macOS Info.plist.");
    }

    internal void RequireRelease(string id, string version)
    {
        if (Id != id || Version != version || version.Split('.') is not [_, _, _] || version.Any(c => c != '.' && !char.IsAsciiDigit(c)))
            throw new InvalidDataException("The bundle ID and three-part numeric version must match the signed release and app.");
        _ = UpdateVersion.Parse(version);
    }
}

[SupportedOSPlatform("macos")]
internal static class MacSystemTool
{
    internal static async Task<string> RunAsync(string executable, string[] arguments, CancellationToken token)
    {
        var start = new ProcessStartInfo(executable) { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var argument in arguments) start.ArgumentList.Add(argument);
        using var process = Process.Start(start) ?? throw new IOException($"Could not start '{executable}'.");
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(60));
        var output = process.StandardOutput.ReadToEndAsync(deadline.Token);
        var errors = process.StandardError.ReadToEndAsync(deadline.Token);
        try
        {
            await process.WaitForExitAsync(deadline.Token).ConfigureAwait(false);
            var detail = (await errors.ConfigureAwait(false)).Trim();
            var result = await output.ConfigureAwait(false);
            if (process.ExitCode != 0)
                throw new InvalidDataException($"'{executable}' rejected the update bundle. {(detail.Length != 0 ? detail : result.Trim())}");
            return result;
        }
        catch (OperationCanceledException) when (!process.HasExited)
        {
            try { process.Kill(entireProcessTree: true); }
            catch (InvalidOperationException) when (process.HasExited) { }
            throw;
        }
    }
}
