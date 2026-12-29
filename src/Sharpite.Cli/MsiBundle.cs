using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Xml.Linq;

namespace Sharpite.Cli;

/// <summary>Builds a Windows Installer package from a staged application using WiX.</summary>
internal sealed class MsiBundle(ProcessRunner processes)
{
    // WiX schema namespace identifier, not network access.
    private static readonly XNamespace Wix = "http://wixtoolset.org/schemas/v4/wxs"; // sonda-ignore: cs/cleartext-url
    private const string InstallFolder = "INSTALLFOLDER";
    private const string ExecutableFile = "ApplicationExecutable";
    private const string ProductIcon = "ProductIcon.ico";
    private const string InstallEvergreen = "InstallWebView2Evergreen";
    private const string NewProduct = "NOT Installed AND NOT (REMOVE~=\"ALL\")";

    internal async Task<int> BuildAsync(string input, string manifestPath, string? output, string? acceptWixEula,
        CancellationToken token, string? authoringOutput = null, string? signCommand = null)
    {
        if (acceptWixEula is not (null or "wix7"))
            throw new ArgumentException("The supported WiX EULA identifier is wix7.");
        if (authoringOutput is not null && (output is not null || acceptWixEula is not null))
            throw new ArgumentException("Use --emit-authoring without --output or --accept-wix-eula.");
        if (authoringOutput is not null && signCommand is not null)
            throw new ArgumentException("Use --sign-command when building an MSI, without --emit-authoring.");
        using var files = WindowsInstallerFiles.Stage(input, manifestPath, token, authoringOutput);
        var wix = files.AuthoringDestination is null
            ? processes.FindTool("wix") ?? throw new FileNotFoundException("Install WiX 5 or later and add wix to PATH.")
            : null;
        var upgradeCode = WindowsInstallerFiles.RequireMsiUpgradeCode(files.Manifest);
        if (wix is null)
        {
            ExportAuthoring(files, upgradeCode, token);
            return 0;
        }

        var majorVersion = await ReadWixMajorVersionAsync(wix, token);
        var culture = files.Manifest.Msi?.Culture ?? "en-US";
        var destination = files.ResolveDestination(output, ".msi", culture == "en-US" ? "" : "-" + culture);
        var signing = signCommand is null ? null : WindowsPackageSigning.Read(signCommand);
        if (signing is not null) await signing.SignAppAsync(processes, files, token);
        var authoring = Path.Combine(files.StagingDirectory, "package.wxs");
        CreateAuthoring(files, upgradeCode, token).Save(authoring);
        var pending = signing is null
            ? Path.Combine(Path.GetDirectoryName(destination)!, $".sharpite-{Guid.NewGuid():N}.msi")
            : Path.Combine(files.StagingDirectory, "sharpite-package.msi");
        try
        {
            List<string> args = ["build", authoring, "-arch", files.Target, "-intermediatefolder",
                files.StagingDirectory, "-pdbtype", "none", "-o", pending];
            if (majorVersion == 7 && acceptWixEula == "wix7") args.AddRange(["-acceptEula", acceptWixEula]);
            var status = await processes.RunAsync(new ProcessStartInfo(wix, args)
            {
                WorkingDirectory = files.StagingDirectory,
            }, token);
            if (status != 0) return status;
            if (signing is not null)
            {
                await signing.SignAsync(processes, pending, token);
                await WindowsInstallerOutput.PublishAsync(pending, destination, token);
            }
            else
            {
                token.ThrowIfCancellationRequested();
                File.Move(pending, destination);
            }
            Console.WriteLine(destination);
            return 0;
        }
        finally { if (signing is null) File.Delete(pending); }
    }

    private static void ExportAuthoring(WindowsInstallerFiles files, Guid upgradeCode, CancellationToken token)
    {
        const string authoring = "package.wxs";
        const string instructions = "build.json";
        var stage = files.StagingDirectory;
        CreateAuthoring(files, upgradeCode, token).Save(Path.Combine(stage, authoring));
        var inventory = Directory.EnumerateFiles(stage, "*", SearchOption.AllDirectories)
            .Select(path => Path.GetRelativePath(stage, path).Replace('\\', '/'))
            .Append(instructions).Order(StringComparer.Ordinal).ToArray();
        File.WriteAllText(Path.Combine(stage, instructions), JsonSerializer.Serialize(new
        {
            schemaVersion = 1,
            architecture = files.Target,
            wixMinimumMajorVersion = 5,
            workingDirectory = ".",
            executable = "wix",
            arguments = new[] { "build", authoring, "-arch", files.Target, "-bindpath", ".", "-intermediatefolder", "obj",
                "-pdbtype", "none", "-o", "package.msi" },
            files = inventory,
        }, new JsonSerializerOptions { WriteIndented = true }));
        token.ThrowIfCancellationRequested();
        files.PublishAuthoring();
        Console.WriteLine(files.AuthoringDestination);
    }

    private async Task<int> ReadWixMajorVersionAsync(string wix, CancellationToken token)
    {
        using var tool = processes.Start(new ProcessStartInfo(wix, ["--version"]) { RedirectStandardOutput = true });
        var output = tool.StandardOutput.ReadToEndAsync(token);
        var status = await tool.SafeHandle.WaitForExitOrKillOnCancellationAsync(token);
        token.ThrowIfCancellationRequested();
        var version = (await output).Trim();
        var dot = version.IndexOf('.');
        if (status.ExitCode != 0 || dot < 1 || !int.TryParse(version.AsSpan(0, dot), out var major) || major < 5)
            throw new InvalidOperationException("Could not read the version of wix. Use the WiX 5 or later command-line tool.");
        return major;
    }

    private static XDocument CreateAuthoring(WindowsInstallerFiles files, Guid upgradeCode, CancellationToken token)
    {
        var manifest = files.Manifest;
        var culture = manifest.Msi?.Culture ?? "en-US";
        var language = culture == "en-US" ? "1033" : CultureInfo.GetCultureInfo(culture).LCID.ToString(CultureInfo.InvariantCulture);
        var messages = manifest.Msi?.Messages;
        var perUser = manifest.Scope == "currentUser";
        var registryRoot = perUser ? "HKCU" : "HKLM";
        var markerKey = $@"Software\Sharpite\Installer\{upgradeCode:N}";
        var scopeKey = $"{manifest.Scope}/";
        // Windows Installer treats 32-bit and 64-bit components as different resources.
        // Keep existing 64-bit identities unchanged, while giving x86 its own identities.
        var componentScope = files.Target == "x86" ? scopeKey + "x86/" : scopeKey;
        // A rebuild of the same version is maintenance rather than a second product at the same install location.
        // Windows Installer requires a distinct ProductCode per language. Keep the existing en-US identity.
        var productIdentity = componentScope + "product/" + manifest.Version;
        var productCode = StableGuid(upgradeCode, culture == "en-US" ? productIdentity : productIdentity + "/" + culture);
        var package = Element("Package", Attribute("Name", manifest.Name), Attribute("Manufacturer", manifest.Publisher),
            Attribute("Version", manifest.Version), Attribute("ProductCode", productCode.ToString("B")),
            Attribute("UpgradeCode", upgradeCode.ToString("B")), new XAttribute("Scope", perUser ? "perUser" : "perMachine"),
            new XAttribute("Language", language), manifest.Msi is not null ? new XAttribute("Codepage", "65001") : null,
            new XAttribute("InstallerVersion", "500"),
            Element("MajorUpgrade", new XAttribute("Schedule", "afterInstallInitialize"),
                new XAttribute("IgnoreLanguage", "yes"),
                Message("DowngradeErrorMessage", messages?.Downgrade,
                    "A newer version of [ProductName] is already installed.", "{productName}", "[ProductName]")),
            Element("Launch", new XAttribute("Condition", perUser ? "Installed OR NOT ALLUSERS" : "Installed OR ALLUSERS = 1"),
                Message("Message", perUser ? messages?.CurrentUserOnly : messages?.AllUsersOnly,
                    perUser ? "This package installs only for the current user."
                    : "This package installs only for all users.")),
            Element("MediaTemplate", new XAttribute("EmbedCab", "yes")),
            Element("Property", new XAttribute("Id", "ARPNOMODIFY"), new XAttribute("Value", "1")),
            Element("SetProperty", new XAttribute("Id", "ARPINSTALLLOCATION"), new XAttribute("Value", "[INSTALLFOLDER]"),
                new XAttribute("After", "CostFinalize"), new XAttribute("Sequence", "execute")));
        const string otherLanguage = "SHARPITESAMEVERSIONOTHERLANGUAGE";
        package.Add(
            Element("Upgrade", new XAttribute("Id", upgradeCode.ToString("B")),
                Element("UpgradeVersion", new XAttribute("Minimum", manifest.Version), new XAttribute("Maximum", manifest.Version),
                    new XAttribute("IncludeMinimum", "yes"), new XAttribute("IncludeMaximum", "yes"),
                    new XAttribute("Language", language), new XAttribute("ExcludeLanguages", "yes"),
                    new XAttribute("OnlyDetect", "yes"), new XAttribute("Property", otherLanguage))),
            Element("Launch", new XAttribute("Condition", $"Installed OR NOT {otherLanguage}"),
                Message("Message", messages?.SameVersionOtherLanguage,
                    "This version of [ProductName] is already installed in a different language.", "{productName}", "[ProductName]")));
        if (files.IconPath is { } icon)
        {
            package.Add(Element("Icon", new XAttribute("Id", ProductIcon), Attribute("SourceFile", files.AuthoringSource(icon))),
                Element("Property", new XAttribute("Id", "ARPPRODUCTICON"), new XAttribute("Value", ProductIcon)));
        }
        var execute = Element("InstallExecuteSequence");
        if (files.DownloadsWebView2Bootstrapper)
        {
            // The deferred launcher checks the runtime using its verified installation
            // token. The immediate sequence may see a different user's registration.
            var scope = perUser ? "user" : "machine";
            var floor = files.WebView2MinimumVersion ?? "0.0.0.1";
            AddWebView2Installer(package, execute, files, files.StageWebView2MsiLauncher(), perUser,
                NewProduct, $"{scope} {floor}", "WebView2EvergreenLauncher");
        }
        else if (files.WebView2MinimumVersion is { } minimum)
            AddWebView2Minimum(package, execute, files, minimum, perUser);
        else if (files.WebView2InstallerPath is { } webView2Installer)
            AddWebView2Prerequisite(package, execute, files, webView2Installer, perUser);
        if (execute.HasElements) package.Add(execute);
        var install = Element("Directory", new XAttribute("Id", InstallFolder), Attribute("Name", manifest.Id));
        package.Add(Element("StandardDirectory", new XAttribute("Id", "ProgramMenuFolder")), Element("StandardDirectory",
            new XAttribute("Id", perUser ? "LocalAppDataFolder" : files.Target == "x86" ? "ProgramFilesFolder" : "ProgramFiles64Folder"), install));

        var feature = Element("Feature", new XAttribute("Id", "Application"), Attribute("Title", manifest.Name),
            new XAttribute("Level", "1"));
        package.Add(feature);
        var directories = new Dictionary<string, XElement>(StringComparer.OrdinalIgnoreCase) { [""] = install };
        foreach (var relative in files.RelativeFiles)
        {
            token.ThrowIfCancellationRequested();
            var directory = GetDirectory(Path.GetDirectoryName(relative) ?? "", directories);
            var isExecutable = relative.Equals(manifest.Executable, StringComparison.Ordinal);
            var identity = relative.Replace('\\', '/').ToUpperInvariant();
            var id = isExecutable ? ExecutableFile : "File_" + IdPart(identity);
            var file = Element("File", new XAttribute("Id", id), Attribute("Name", Path.GetFileName(relative)),
                Attribute("Source", files.AuthoringSource(Path.Combine(files.PayloadDirectory, relative))),
                new XAttribute("KeyPath", perUser ? "no" : "yes"));
            var component = Component("Payload_" + IdPart(identity), StableGuid(upgradeCode, componentScope + "file/" + identity), feature);
            component.Add(file);
            if (perUser) component.Add(RegistryValue(registryRoot, markerKey, id, "1", keyPath: true, type: "integer"));
            if (isExecutable)
            {
                file.Add(CreateShortcut(files, advertised: !perUser));
                if (manifest.Schemes is { Length: > 0 } || manifest.FileAssociations is { Length: > 0 })
                    AddShellRegistration(package, component, registryRoot, markerKey, manifest, upgradeCode);
            }
            directory.Add(component);
        }

        if (perUser)
        {
            var folders = Component("CreatedDirectories", StableGuid(upgradeCode, componentScope + "directories"), feature);
            folders.Add(RegistryValue(registryRoot, markerKey, "Directories", "1", keyPath: true, type: "integer"));
            foreach (var directory in directories.Values.Reverse())
            {
                var id = (string)directory.Attribute("Id")!;
                folders.Add(Element("RemoveFolder", new XAttribute("Id", "Remove_" + id),
                    new XAttribute("Directory", id), new XAttribute("On", "uninstall")));
            }
            install.Add(folders);
        }
        return new XDocument(Element("Wix", package));
    }

    private static void AddWebView2Prerequisite(XElement package, XElement execute, WindowsInstallerFiles files,
        string installer, bool perUser)
    {
        const string machineVersion = "SHARPITE_WEBVIEW2_MACHINE_VERSION";
        const string userVersion = "SHARPITE_WEBVIEW2_USER_VERSION";
        var condition = $"{NewProduct} AND {Missing(machineVersion)}";
        package.Add(Search(machineVersion, "HKLM"));
        if (perUser)
        {
            package.Add(Search(userVersion, "HKCU"));
            condition += $" AND {Missing(userVersion)}";
        }
        AddWebView2Installer(package, execute, files, installer, perUser, condition);

        static string Missing(string property) => $"(NOT {property} OR {property} = \"0.0.0.0\")";

        static XElement Search(string property, string hive) =>
            Element("Property", new XAttribute("Id", property), new XAttribute("Secure", "yes"),
                Element("RegistrySearch", new XAttribute("Id", property), new XAttribute("Root", hive),
                    Attribute("Key", WindowsInstallerFiles.WebView2RuntimeKey), new XAttribute("Name", "pv"),
                    new XAttribute("Type", "raw"), new XAttribute("Bitness", "always32")));
    }

    private static void AddWebView2Minimum(XElement package, XElement execute, WindowsInstallerFiles files,
        string minimum, bool perUser)
    {
        const string helper = "WebView2MinimumHelper";
        const string check = "CheckWebView2Minimum";
        const string verify = "VerifyWebView2Minimum";
        const string setData = "SetVerifyWebView2MinimumData";
        var scope = perUser ? "user" : "machine";
        var needsRuntime = $"{NewProduct} AND NOT (SharpiteWebView2Ready = \"1\")";
        package.Add(Element("Binary", new XAttribute("Id", helper),
                Attribute("SourceFile", files.AuthoringSource(files.StageWebView2MsiHelper()))),
            Element("Property", new XAttribute("Id", "SharpiteWebView2Minimum"), Attribute("Value", minimum)),
            Element("Property", new XAttribute("Id", "SharpiteWebView2Scope"), new XAttribute("Value", scope)),
            Element("CustomAction", new XAttribute("Id", check), new XAttribute("BinaryRef", helper),
                new XAttribute("DllEntry", check), new XAttribute("Execute", "immediate"), new XAttribute("Return", "check")));
        execute.Add(Element("Custom", new XAttribute("Action", check), new XAttribute("Before", "LaunchConditions"),
            new XAttribute("Condition", NewProduct)));

        if (files.WebView2InstallerPath is not { } installer)
        {
            // LaunchConditions also runs in the UI sequence, where the private check result is unavailable.
            const string require = "RequireWebView2Minimum";
            package.Add(Element("CustomAction", new XAttribute("Id", require), Message("Error",
                files.Manifest.Msi?.Messages?.WebView2Required,
                $"Install or update the Microsoft Edge WebView2 Evergreen Runtime to {minimum} or later, then retry.",
                "{minimumVersion}", minimum)));
            execute.Add(Element("Custom", new XAttribute("Action", require), new XAttribute("After", "LaunchConditions"),
                new XAttribute("Condition", needsRuntime)));
            return;
        }

        AddWebView2Installer(package, execute, files, installer, perUser, needsRuntime);
        package.Add(Element("SetProperty", new XAttribute("Id", verify), new XAttribute("Action", setData),
                Attribute("Value", $"{scope}|{minimum}"), new XAttribute("After", InstallEvergreen),
                new XAttribute("Sequence", "execute"), new XAttribute("Condition", needsRuntime)),
            Element("CustomAction", new XAttribute("Id", verify), new XAttribute("BinaryRef", helper),
                new XAttribute("DllEntry", verify), new XAttribute("Execute", "deferred"),
                new XAttribute("Return", "check"), new XAttribute("Impersonate", perUser ? "yes" : "no")));
        execute.Add(Element("Custom", new XAttribute("Action", verify), new XAttribute("After", setData),
            new XAttribute("Condition", needsRuntime)));
    }

    private static void AddWebView2Installer(XElement package, XElement execute, WindowsInstallerFiles files,
        string installer, bool perUser, string condition, string command = "/silent /install",
        string binary = "WebView2RuntimeInstaller")
    {
        package.Add(Element("Binary", new XAttribute("Id", binary), Attribute("SourceFile", files.AuthoringSource(installer))),
            Element("CustomAction", new XAttribute("Id", InstallEvergreen), new XAttribute("BinaryRef", binary),
                new XAttribute("ExeCommand", command), new XAttribute("Execute", "deferred"),
                new XAttribute("Return", "check"), new XAttribute("Impersonate", perUser ? "yes" : "no")));
        // Keep removal within the app transaction and provision before the new app's files.
        execute.Add(Element("Custom", new XAttribute("Action", InstallEvergreen),
            new XAttribute("After", "RemoveExistingProducts"), new XAttribute("Condition", condition)));
    }

    private static XElement GetDirectory(string relative, Dictionary<string, XElement> directories)
    {
        if (directories.TryGetValue(relative, out var existing)) return existing;
        var parent = GetDirectory(Path.GetDirectoryName(relative) ?? "", directories);
        var identity = relative.Replace('\\', '/').ToUpperInvariant();
        var created = Element("Directory", new XAttribute("Id", "Directory_" + IdPart(identity)),
            Attribute("Name", Path.GetFileName(relative)));
        parent.Add(created);
        directories.Add(relative, created);
        return created;
    }

    private static XElement CreateShortcut(WindowsInstallerFiles files, bool advertised)
    {
        var shortcut = Element("Shortcut", new XAttribute("Id", "ApplicationStartMenu"),
            Attribute("Name", files.ShortcutName), Attribute("Description", files.Manifest.Name),
            new XAttribute("Directory", "ProgramMenuFolder"), new XAttribute("WorkingDirectory", InstallFolder),
            new XAttribute("Advertise", advertised ? "yes" : "no"));
        if (files.IconPath is not null) shortcut.Add(new XAttribute("Icon", ProductIcon));
        return shortcut;
    }

    private static void AddShellRegistration(XElement package, XElement component, string root, string markerKey,
        WindowsInstallManifest manifest, Guid upgradeCode)
    {
        const string classes = @"Software\Classes\";
        var name = MsiLiteral(manifest.Name);
        var capabilities = markerKey + @"\Capabilities";
        component.Add(RegistryValue(root, capabilities, "ApplicationName", name),
            RegistryValue(root, capabilities, "ApplicationDescription", name),
            RegistryValue(root, @"Software\RegisteredApplications", manifest.Id, capabilities));

        foreach (var scheme in manifest.Schemes ?? [])
        {
            var normalized = scheme.ToLowerInvariant();
            var progId = "Sharpite.Url." + IdPart($"{upgradeCode:N}/{normalized}");
            var key = classes + normalized;
            var owner = upgradeCode.ToString("N");
            RequireOwnedProtocol(package, root, key, normalized, owner);
            AddOpenCommand(component, root, key, "URL:" + name);
            AddOpenCommand(component, root, classes + progId, "URL:" + name);
            component.Add(RegistryValue(root, key, "URL Protocol", ""),
                RegistryValue(root, key, "SharpiteOwner", owner),
                RegistryValue(root, classes + progId, "URL Protocol", ""),
                RegistryValue(root, capabilities + @"\URLAssociations", normalized, progId));
        }
        foreach (var association in manifest.FileAssociations ?? [])
        {
            var progId = "Sharpite.File." + IdPart($"{upgradeCode:N}/{association.MimeType.ToUpperInvariant()}");
            AddOpenCommand(component, root, classes + progId, MsiLiteral(association.Name));
            foreach (var extension in association.Extensions)
            {
                var normalized = "." + extension.ToLowerInvariant();
                component.Add(RegistryValue(root, classes + normalized + @"\OpenWithProgids", progId, ""),
                    RegistryValue(root, capabilities + @"\FileAssociations", normalized, progId));
            }
        }
    }

    private static void RequireOwnedProtocol(XElement package, string root, string key, string scheme, string owner)
    {
        var id = IdPart(scheme);
        var command = "PROTOCOL_COMMAND_" + id;
        var otherCommand = "OTHER_PROTOCOL_COMMAND_" + id;
        var marker = "PROTOCOL_OWNER_" + id;
        var commandKey = key + @"\shell\open\command";
        package.Add(Search(command, root, commandKey, null),
            Search(otherCommand, root == "HKCU" ? "HKLM" : "HKCU", commandKey, null),
            Search(marker, root, key, "SharpiteOwner"),
            Element("Launch", new XAttribute("Condition",
                    $"Installed OR (NOT {command} AND NOT {otherCommand}) OR ({command} AND {marker} = \"{owner}\")"),
                Attribute("Message", $"Another application already handles the {scheme} URL scheme.")));

        static XElement Search(string property, string hive, string path, string? name) =>
            Element("Property", new XAttribute("Id", property), new XAttribute("Secure", "yes"),
                Element("RegistrySearch", new XAttribute("Id", property), new XAttribute("Root", hive),
                    Attribute("Key", path), name is null ? null : Attribute("Name", name), new XAttribute("Type", "raw")));
    }

    private static void AddOpenCommand(XElement component, string root, string key, string displayName) =>
        component.Add(RegistryValue(root, key, null, displayName),
            RegistryValue(root, key + @"\DefaultIcon", null, $"\"[#{ExecutableFile}]\",0"),
            RegistryValue(root, key + @"\shell\open\command", null, $"\"[#{ExecutableFile}]\" \"%1\""));

    private static XElement RegistryValue(string root, string key, string? name, string value,
        bool keyPath = false, string type = "string") =>
        Element("RegistryValue", new XAttribute("Root", root), Attribute("Key", key),
            name is null ? null : Attribute("Name", name), new XAttribute("Type", type), Attribute("Value", value),
            keyPath ? new XAttribute("KeyPath", "yes") : null);

    private static XElement Component(string id, Guid guid, XElement feature)
    {
        feature.Add(Element("ComponentRef", new XAttribute("Id", id)));
        return Element("Component", new XAttribute("Id", id), new XAttribute("Guid", guid.ToString("B")));
    }

    private static XElement Element(string name, params object?[] children) => new(Wix + name, children);

    private static XAttribute Attribute(string name, string value) =>
        new(name, value.Replace("$", "$$", StringComparison.Ordinal).Replace("!(", "!!(", StringComparison.Ordinal));

    private static XAttribute Message(string name, string? translation, string fallback, string? placeholder = null,
        string? substitution = null)
    {
        if (translation is null) return Attribute(name, fallback);
        var text = MsiLiteral(translation);
        if (placeholder is not null) text = text.Replace(placeholder, substitution, StringComparison.Ordinal);
        if (text.Length > 255) throw new ArgumentException("An MSI message exceeds 255 characters after escaping.");
        return Attribute(name, text);
    }

    private static string MsiLiteral(string value)
    {
        var text = new StringBuilder(value.Length);
        foreach (var c in value)
        {
            if (c is '[' or ']') text.Append("[\\").Append(c).Append(']');
            else text.Append(c);
        }
        return text.ToString();
    }

    private static string IdPart(string value) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)).AsSpan(0, 12));

    private static Guid StableGuid(Guid upgradeCode, string value)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes($"{upgradeCode:N}/{value}"));
        hash[6] = (byte)((hash[6] & 15) | 0x80);
        hash[8] = (byte)((hash[8] & 63) | 0x80);
        return new Guid(hash.AsSpan(0, 16), bigEndian: true);
    }
}
