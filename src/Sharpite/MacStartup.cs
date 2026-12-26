using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text;
using System.Xml;
using System.Xml.Linq;
using Microsoft.Win32.SafeHandles;

namespace Sharpite;

internal static partial class MacStartup
{
    private const int MaxEntrySize = 64 * 1024;
    private const int MaxBundleInfoSize = 1024 * 1024;
    private const FileAttributes SpecialFile = FileAttributes.Directory | FileAttributes.Device | FileAttributes.ReparsePoint;
    // Mask rejects group/other writable paths.
    private const UnixFileMode OtherWriters = UnixFileMode.GroupWrite | UnixFileMode.OtherWrite; // sonda-ignore: cs/world-permissions
    private static readonly UTF8Encoding Utf8 = new(false, true);

    [SupportedOSPlatform("macos")]
    internal static bool Set(string appId, string? executable, int mode, IReadOnlyList<string> arguments) =>
        SetCore(LaunchAgentsDirectory(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)),
            appId, executable, mode, arguments, installed: true);

    internal static bool Set(string directory, string appId, string? executable, int mode, IReadOnlyList<string> arguments) =>
        SetCore(directory, appId, executable, mode, arguments, installed: false);

    internal static string LaunchAgentsDirectory(string home) =>
        Path.IsPathFullyQualified(home) ? Path.Combine(home, "Library", "LaunchAgents") :
        throw new InvalidOperationException("The user's home directory is unavailable.");

    internal static string Label(string appId) => "com.sharpite.startup." + SharpiteApp.StorageKey(appId).ToLowerInvariant();

    private static bool SetCore(string directory, string appId, string? executable, int mode,
        IReadOnlyList<string> arguments, bool installed)
    {
        if (mode is < -1 or > 1) throw new ArgumentOutOfRangeException(nameof(mode));
        if (!Path.IsPathFullyQualified(directory)) throw new ArgumentException("Expected an absolute LaunchAgents directory.", nameof(directory));
        ArgumentException.ThrowIfNullOrWhiteSpace(appId);
        ArgumentNullException.ThrowIfNull(arguments);
        var (target, bundleId) = LaunchTarget(appId, executable, installed);
        var label = Label(appId);
        var path = Path.Combine(directory, label + ".plist");
        try
        {
            using var mutex = new Mutex(false, "Sharpite.MacStartup." + label,
                new NamedWaitHandleOptions { CurrentUserOnly = true, CurrentSessionOnly = false });
            bool owns;
            try { owns = mutex.WaitOne(TimeSpan.FromSeconds(2)); }
            catch (AbandonedMutexException) { owns = true; }
            if (!owns) throw new IOException("The startup entry is busy. Retry the operation.");
            try
            {
                var parent = Path.GetDirectoryName(directory)!;
                bool parentExists = CheckDirectory(parent);
                bool directoryExists = CheckDirectory(directory);
                if (!directoryExists && mode != 1) return false;
                var existing = directoryExists ? OwnEntry(path, label, target, bundleId) : null;
                if (mode == -1) return existing is not null;
                if (mode == 0)
                {
                    if (existing is not null)
                    {
                        CheckUnchanged(path, existing);
                        File.Delete(path);
                    }
                    return false;
                }

                var updated = Render(label, target, bundleId, arguments);
                if (existing is not null && existing.AsSpan().SequenceEqual(updated)) return true;
                if (!parentExists || !directoryExists)
                {
                    if (OperatingSystem.IsMacOS())
                        Directory.CreateDirectory(directory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
                    else Directory.CreateDirectory(directory);
                }
                if (!CheckDirectory(parent) || !CheckDirectory(directory))
                    throw new IOException("The startup directory changed during access.");
                Publish(path, updated, existing);
                return true;
            }
            finally { mutex.ReleaseMutex(); }
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or XmlException
            or System.Security.SecurityException or DecoderFallbackException)
        {
            throw new InvalidOperationException("The macOS startup entry is inaccessible, invalid or belongs to another installation.", ex);
        }
    }

    internal static (string Target, string BundleId) LaunchTarget(string appId, string? executable, bool installed)
    {
        const string message = "Startup requires the executable of a stable installed macOS .app bundle.";
        if (string.IsNullOrEmpty(executable) || !Path.IsPathFullyQualified(executable))
            throw new PlatformNotSupportedException(message);
        var target = Path.GetFullPath(executable);
        var name = Path.GetFileName(target);
        var commands = new FileInfo(target).Directory;
        var contents = commands?.Parent;
        var bundle = contents?.Parent;
        if (commands?.Name != "MacOS" || contents?.Name != "Contents" || bundle is null ||
            !bundle.Name.EndsWith(".app", StringComparison.OrdinalIgnoreCase) ||
            name.Equals("dotnet", StringComparison.OrdinalIgnoreCase) || name.EndsWith(".dll", StringComparison.OrdinalIgnoreCase) ||
            (installed && IsTransient(target)))
            throw new PlatformNotSupportedException(message);
        try
        {
            if (!IsDirectory(commands.FullName) || !IsDirectory(contents.FullName) || !IsDirectory(bundle.FullName) ||
                !IsRegularFile(target))
                throw new PlatformNotSupportedException(message);
            if (installed && OperatingSystem.IsMacOS() &&
                // Checks existing executable bits, grants none.
                (File.GetUnixFileMode(target) & (UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute)) == 0) // sonda-ignore: cs/world-permissions
                throw new PlatformNotSupportedException(message);
            var manifest = Path.Combine(contents.FullName, "Info.plist");
            if (!IsRegularFile(manifest)) throw new PlatformNotSupportedException(message);
            var plist = ReadBytes(manifest, MaxBundleInfoSize);
            if (plist.AsSpan().StartsWith("bplist00"u8))
            {
                if (!OperatingSystem.IsMacOS())
                    throw new PlatformNotSupportedException("Reading a binary macOS Info.plist requires macOS.");
                using var lifetime = new CancellationTokenSource(TimeSpan.FromSeconds(3));
                var xml = MacSystemTool.RunAsync("/usr/bin/plutil", ["-convert", "xml1", "-o", "-", "--", manifest], lifetime.Token)
                    .GetAwaiter().GetResult();
                plist = Utf8.GetBytes(xml);
                if (plist.Length > MaxBundleInfoSize) throw new InvalidDataException("The bundle property list is too large.");
            }
            var properties = ReadPlist(plist);
            if (ReadString(properties, "CFBundlePackageType") != "APPL" ||
                ReadString(properties, "CFBundleExecutable") != name)
                throw new PlatformNotSupportedException(message);
            var bundleId = properties.ContainsKey("CFBundleIdentifier") ? ReadString(properties, "CFBundleIdentifier") : appId;
            if (bundleId is not { Length: > 0 and <= 255 } || !bundleId.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '-'))
                throw new PlatformNotSupportedException("Startup requires a valid macOS bundle identifier.");
            return (target, bundleId);
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or XmlException
            or OperationCanceledException or DecoderFallbackException)
        {
            throw new PlatformNotSupportedException(message, ex);
        }
    }

    private static bool IsTransient(string target)
    {
        // Rejects transient application locations, does not create files.
        string[] prefixes = ["/tmp/", "/private/tmp/", "/var/tmp/", "/private/var/tmp/", "/var/folders/", // sonda-ignore: cs/public-tmp
            "/private/var/folders/", "/Volumes/"];
        var temporary = Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.GetTempPath()));
        return prefixes.Any(prefix => target.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) ||
            target.Split(Path.DirectorySeparatorChar).Contains("AppTranslocation", StringComparer.OrdinalIgnoreCase) ||
            (temporary != Path.GetPathRoot(temporary) &&
                target.StartsWith(temporary + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase));
    }

    private static byte[]? OwnEntry(string path, string label, string target, string bundleId)
    {
        if (!DesktopOpener.TryAttributes(path, out _) && new FileInfo(path).LinkTarget is null) return null;
        if (!IsRegularFile(path) || !IsPrivate(path))
            throw new IOException("Expected a private user-owned regular startup entry.");
        var current = ReadBytes(path, MaxEntrySize);
        var fields = ReadPlist(current);
        if (!fields.TryGetValue("ProgramArguments", out var array) || array.Name != "array")
            throw new IOException("The startup entry does not match this installation.");
        var items = array.Elements().ToArray();
        if (items.Length == 0 || items.Any(item => item.Name != "string" || item.HasElements) || items[0].Value != target ||
            !current.AsSpan().SequenceEqual(Render(label, target, bundleId, items.Skip(1).Select(item => item.Value).ToArray())))
            throw new IOException("The startup entry does not match this installation.");
        return current;
    }

    private static byte[] Render(string label, string target, string bundleId, IReadOnlyList<string> arguments)
    {
        var argv = new XElement("array", new XElement("string", target));
        using var fingerprint = new MemoryStream();
        using (var fields = new BinaryWriter(fingerprint, Utf8, leaveOpen: true))
        {
            foreach (var argument in arguments)
            {
                ArgumentNullException.ThrowIfNull(argument);
                if (argument.Length > MaxEntrySize)
                    throw new ArgumentException("The startup arguments are too large.", nameof(arguments));
                fields.Write(argument);
                if (fingerprint.Length > MaxEntrySize)
                    throw new ArgumentException("The startup arguments are too large.", nameof(arguments));
                argv.Add(new XElement("string", argument));
            }
        }
        // The comment is ignored by launchd. It detects edits before Sharpite updates an older argument list.
        var digest = Convert.ToHexString(SHA256.HashData(fingerprint.ToArray()));
        var document = new XDocument(new XDeclaration("1.0", "UTF-8", null),
            // Required Apple plist DOCTYPE identifier; emitting XML does not retrieve the DTD.
            new XDocumentType("plist", "-//Apple//DTD PLIST 1.0//EN", "http://www.apple.com/DTDs/PropertyList-1.0.dtd", null), // sonda-ignore: cs/cleartext-url
            new XComment(" Sharpite startup arguments " + digest + " "),
            new XElement("plist", new XAttribute("version", "1.0"),
                new XElement("dict", new XElement("key", "Label"), new XElement("string", label),
                    new XElement("key", "AssociatedBundleIdentifiers"), new XElement("string", bundleId),
                    new XElement("key", "ProgramArguments"), argv,
                    new XElement("key", "LimitLoadToSessionType"), new XElement("string", "Aqua"),
                    new XElement("key", "RunAtLoad"), new XElement("true"))));
        using var output = new MemoryStream();
        using (var writer = XmlWriter.Create(output, new XmlWriterSettings
        {
            Encoding = Utf8, Indent = true, NewLineChars = "\n", NewLineHandling = NewLineHandling.Entitize
        }))
            document.Save(writer);
        if (output.Length > MaxEntrySize) throw new ArgumentException("The startup entry is too large.", nameof(arguments));
        return output.ToArray();
    }

    private static Dictionary<string, XElement> ReadPlist(byte[] bytes)
    {
        using var stream = new MemoryStream(bytes, writable: false);
        using var reader = XmlReader.Create(stream, new XmlReaderSettings
        {
            DtdProcessing = DtdProcessing.Ignore,
            XmlResolver = null,
            MaxCharactersInDocument = MaxBundleInfoSize,
        });
        var root = XDocument.Load(reader, LoadOptions.PreserveWhitespace).Root;
        if (root?.Name != "plist" || root.Elements().ToArray() is not [var dict] || dict.Name != "dict")
            throw new InvalidDataException("Expected a property-list dictionary.");
        var items = dict.Elements().ToArray();
        if (items.Length % 2 != 0) throw new InvalidDataException("Invalid property-list dictionary.");
        var properties = new Dictionary<string, XElement>(StringComparer.Ordinal);
        for (var index = 0; index < items.Length; index += 2)
            if (items[index].Name != "key" || items[index].HasElements || !properties.TryAdd(items[index].Value, items[index + 1]))
                throw new InvalidDataException("Invalid or duplicate property-list key.");
        return properties;
    }

    private static string? ReadString(Dictionary<string, XElement> properties, string key) =>
        properties.TryGetValue(key, out var item) && item.Name == "string" && !item.HasElements ? item.Value : null;

    private static byte[] ReadBytes(string path, int maximum)
    {
        using var stream = OpenRead(path);
        if (!stream.CanSeek || stream.Length is <= 0 || stream.Length > maximum)
            throw new IOException("Invalid property-list size.");
        var bytes = new byte[(int)stream.Length];
        stream.ReadExactly(bytes);
        if (stream.ReadByte() != -1) throw new IOException("The property list changed during access.");
        return bytes;
    }

    private static FileStream OpenRead(string path)
    {
        if (!OperatingSystem.IsMacOS()) return new(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        const int flags = 0x01000000 | 0x100 | 4; // O_CLOEXEC | O_NOFOLLOW | O_NONBLOCK
        var descriptor = OpenNative(path, flags);
        if (descriptor < 0) throw new IOException("Cannot open the property list without following links.");
        var handle = new SafeFileHandle((nint)descriptor, ownsHandle: true);
        try { return new(handle, FileAccess.Read); }
        catch { handle.Dispose(); throw; }
    }

    private static void CheckUnchanged(string path, byte[] original)
    {
        if (!IsRegularFile(path) || !IsPrivate(path) || !ReadBytes(path, MaxEntrySize).AsSpan().SequenceEqual(original))
            throw new IOException("The startup entry changed before it could be updated.");
    }

    private static void Publish(string path, byte[] updated, byte[]? original)
    {
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        var options = new FileStreamOptions { Mode = FileMode.CreateNew, Share = FileShare.None, Access = FileAccess.Write };
        if (OperatingSystem.IsMacOS()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        var created = false;
        try
        {
            using (var stream = new FileStream(temporary, options))
            {
                created = true;
                stream.Write(updated);
                stream.Flush(flushToDisk: true);
            }
            if (original is not null) CheckUnchanged(path, original);
            File.Move(temporary, path, overwrite: original is not null);
            created = false;
        }
        finally
        {
            if (created) File.Delete(temporary);
        }
    }

    private static bool CheckDirectory(string path)
    {
        if (!DesktopOpener.TryAttributes(path, out _) && new DirectoryInfo(path).LinkTarget is null) return false;
        if (!IsDirectory(path) || !IsPrivate(path))
            throw new IOException("Expected a private user-owned startup directory.");
        return true;
    }

    private static bool IsDirectory(string path) => DesktopOpener.TryAttributes(path, out var attributes) &&
        (attributes & SpecialFile) == FileAttributes.Directory;

    private static bool IsRegularFile(string path) => DesktopOpener.TryAttributes(path, out var attributes) &&
        (attributes & SpecialFile) == 0;

    private static bool IsPrivate(string path)
    {
        if (!OperatingSystem.IsMacOS()) return true;
        if ((File.GetUnixFileMode(path) & OtherWriters) != 0) return false;
        var list = new DarwinAttributeList { Count = 5, Common = 0x00008000 }; // ATTR_CMN_OWNERID
        const nuint nofollow = 1; // FSOPT_NOFOLLOW
        return GetAttributes(path, ref list, out var result, 8, nofollow) == 0 &&
            result.Length == 8 && result.UserId == GetEffectiveUserId();
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DarwinAttributeList
    {
        internal ushort Count, Reserved;
        internal uint Common, Volume, Directory, File, Fork;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DarwinOwner
    {
        internal uint Length, UserId;
    }

    [LibraryImport("/usr/lib/libSystem.B.dylib", EntryPoint = "getattrlist", StringMarshalling = StringMarshalling.Utf8)]
    private static partial int GetAttributes(string path, ref DarwinAttributeList list, out DarwinOwner result,
        nuint size, nuint options);

    [LibraryImport("/usr/lib/libSystem.B.dylib", EntryPoint = "geteuid")]
    private static partial uint GetEffectiveUserId();

    [LibraryImport("/usr/lib/libSystem.B.dylib", EntryPoint = "open", StringMarshalling = StringMarshalling.Utf8)]
    private static partial int OpenNative(string path, int flags);
}
