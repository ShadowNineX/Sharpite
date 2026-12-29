using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace Sharpite;

internal static partial class LinuxStartup
{
    private const string Header = "[Desktop Entry]\nType=Application\nName=";
    private const string DigestKey = "X-Sharpite-EntryDigest-v1=";
    private const string LauncherKey = "X-Sharpite-Launcher-v1=";
    private const int MaxEntrySize = 64 * 1024;
    // Mask rejects group/other writable startup entries.
    private const UnixFileMode OtherWriters = UnixFileMode.GroupWrite | UnixFileMode.OtherWrite; // sonda-ignore: cs/world-permissions
    private static readonly UTF8Encoding Utf8 = new(false, true);
    private sealed record Registration(string Command, string? Launcher);

    [SupportedOSPlatform("linux")]
    internal static bool Set(string appId, string name, string? executable, int mode) =>
        Set(appId, name, executable, mode, []);

    [SupportedOSPlatform("linux")]
    internal static bool Set(string appId, string name, string? executable, int mode, IReadOnlyList<string> arguments) =>
        Set(ConfigDirectory(Environment.GetEnvironmentVariable("XDG_CONFIG_HOME"),
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)), appId, name, executable, mode, arguments);

    [SupportedOSPlatform("linux")]
    internal static bool Set(string directory, string appId, string name, string? executable, int mode) =>
        Set(directory, appId, name, executable, mode, []);

    [SupportedOSPlatform("linux")]
    internal static bool Set(string directory, string appId, string name, string? executable, int mode, IReadOnlyList<string> arguments)
    {
        if (mode is < -1 or > 1) throw new ArgumentOutOfRangeException(nameof(mode));
        var executablePath = LaunchTarget(executable);
        var target = QuoteExec(executablePath);
        var key = SharpiteApp.StorageKey(appId);
        var suffix = $"\nTerminal=false\nX-Sharpite-Owner={key}\n";

        try
        {
            string? launcher = null, launcherDigest = null, command = null;
            var absoluteDirectory = Path.GetFullPath(directory);
            if (mode == 1)
            {
                if (RequiresLauncher(executablePath) || arguments.Any(RequiresLauncher))
                {
                    launcher = BuildLauncher(executablePath, arguments);
                    launcherDigest = Digest(launcher);
                    command = LauncherCommand(absoluteDirectory, key, launcherDigest);
                    directory = absoluteDirectory;
                    if (!HasTrustedLauncherAncestry(directory, allowMissing: true))
                        throw new IOException("The startup launcher requires a trusted directory path.");
                }
                else command = BuildExec(target, arguments);
            }
            if (mode == 1)
                Directory.CreateDirectory(directory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            else if (!EntryExists(directory)) return false;

            if (!LinuxFiles.TryRead(directory, out var expectedDirectory) || !expectedDirectory.IsDirectory ||
                expectedDirectory.Owner != LinuxFiles.EffectiveUser() || (expectedDirectory.Permissions & OtherWriters) != 0)
                throw new IOException("The startup directory must be a private user-owned directory.");

            using var directoryHandle = Open(directory);
            if (!LinuxFiles.TryRead(directoryHandle, out var actualDirectory) || !actualDirectory.SameIdentity(expectedDirectory))
                throw new IOException("The startup directory changed during access.");

            // Hold the directory lock across ownership checks and mutations. An open directory handle
            // keeps all relative paths bound to that directory if it is renamed during an operation.
            Lock(directoryHandle);
            bool retained = false;
            try
            {
                directoryHandle.DangerousAddRef(ref retained);
                // The explicit reference remains held until every relative-path operation completes.
                var location = $"/proc/self/fd/{directoryHandle.DangerousGetHandle().ToInt64()}"; // sonda-ignore: cs/dangerous-get-handle
                var path = $"{location}/Sharpite-{key}.desktop";
                var previous = ReadOwnedExec(path, target, suffix, absoluteDirectory, key, out var status);
                var priorLauncher = previous?.Launcher is { } priorDigest
                    ? Path.Combine(location, LauncherName(key, priorDigest)) : null;
                if (mode == 0 && previous is not null)
                {
                    EnsureUnchanged(path, status);
                    File.Delete(path);
                    if (priorLauncher is not null) RemoveOwnedLauncher(priorLauncher, previous.Launcher!, executablePath);
                    return false;
                }
                // Desktop loaders open the absolute name later, outside our locked directory handle.
                // Every ancestor must prevent untrusted replacement of the next component.
                bool trustedLauncherPath = (launcher is not null || priorLauncher is not null) &&
                    HasTrustedLauncherAncestry(absoluteDirectory, allowMissing: false) &&
                    LinuxFiles.TryRead(absoluteDirectory, out var namedDirectory) && namedDirectory.SameIdentity(actualDirectory);
                if (launcher is not null && !trustedLauncherPath)
                    throw new IOException("The startup launcher requires a trusted directory path.");
                if (command is null) return previous is not null && (priorLauncher is null ||
                    (trustedLauncherPath && TryOwnedLauncher(priorLauncher, previous.Launcher!, executablePath, out _)));

                if (string.Equals(previous?.Command, command, StringComparison.Ordinal) &&
                    (priorLauncher is null || TryOwnedLauncher(priorLauncher, previous!.Launcher!, executablePath, out _)))
                    return true;

                var display = string.IsNullOrWhiteSpace(name) ? appId : name;
                var entry = $"{Header}{EscapeValue(display)}\nExec={command}{suffix}";
                if (launcherDigest is not null) entry += $"{LauncherKey}{launcherDigest}:{Digest(target)}\n";
                if (arguments.Count != 0 || launcherDigest is not null) entry += $"{DigestKey}{Digest(entry)}\n";
                string? newLauncher = launcherDigest is null ? null : Path.Combine(location, LauncherName(key, launcherDigest));
                bool createdLauncher = false;
                try
                {
                    if (newLauncher is not null)
                    {
                        if (!EntryExists(newLauncher))
                        {
                            Publish(newLauncher, launcher!, previous: null);
                            createdLauncher = true;
                        }
                        if (!TryOwnedLauncher(newLauncher, launcherDigest!, executablePath, out _))
                            throw new IOException("The startup launcher does not match this installation.");
                    }
                    Publish(path, entry, previous is null ? null : status);
                }
                catch
                {
                    if (createdLauncher && newLauncher != priorLauncher)
                        RemoveOwnedLauncher(newLauncher!, launcherDigest!, executablePath);
                    throw;
                }
                if (priorLauncher is not null && priorLauncher != newLauncher)
                    RemoveOwnedLauncher(priorLauncher, previous!.Launcher!, executablePath);
                return true;
            }
            finally { if (retained) directoryHandle.DangerousRelease(); }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or DecoderFallbackException)
        {
            throw new InvalidOperationException("The Linux startup entry is inaccessible, invalid or belongs to another installation.", ex);
        }
    }

    internal static string ConfigDirectory(string? configHome, string home)
    {
        var config = !string.IsNullOrEmpty(configHome) && Path.IsPathFullyQualified(configHome) ? configHome :
            Path.IsPathFullyQualified(home) ? Path.Combine(home, ".config") : null;
        if (config is null) throw new InvalidOperationException("The user's configuration directory is unavailable.");
        return Path.Combine(config, "autostart");
    }

    internal static string QuoteExec(string path)
    {
        // Exec excludes '=' and control/non-ASCII characters. GIO checks the executable before expanding
        // field codes, so a literal '%' encoded as '%%' still fails its executable lookup.
        if (path.Any(c => c is < ' ' or > '~' or '=' or '%'))
            throw new PlatformNotSupportedException("The Linux startup executable path cannot be represented in a desktop entry.");

        return QuoteExecToken(path);
    }

    private static string BuildExec(string target, IReadOnlyList<string> arguments)
    {
        var command = new StringBuilder(target);
        foreach (var argument in arguments)
        {
            ValidateArgument(argument, command.Length);
            command.Append(' ').Append(QuoteExecToken(argument));
        }
        return command.ToString();
    }

    private static bool RequiresLauncher(string value) => value.AsSpan().ContainsAny('\\', '$', '`');

    private static void ValidateArgument(string argument, int length)
    {
        if (argument.Length > MaxEntrySize || length > MaxEntrySize)
            throw new IOException("The startup entry is too large.");
        if (argument.Any(character => char.IsControl(character) && character is not ('\n' or '\r' or '\t')))
            throw new ArgumentException("The Linux startup argument contains an unsupported control character.");
    }

    private static string LauncherName(string key, string digest) => $"Sharpite-{key}-{digest}.sh";

    [SupportedOSPlatform("linux")]
    private static bool HasTrustedLauncherAncestry(string directory, bool allowMissing)
    {
        var root = Path.GetPathRoot(directory)!;
        var components = directory[root.Length..].Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries);
        var current = root;
        uint owner = LinuxFiles.EffectiveUser();
        foreach (var component in components.Prepend(string.Empty))
        {
            current = Path.Combine(current, component);
            if (!LinuxFiles.TryRead(current, out var status))
                return allowMissing && !EntryExists(current);
            if (!status.IsDirectory || (status.Owner != 0 && status.Owner != owner))
                return false;
            // A root-owned sticky directory, such as /tmp, protects a trusted owner's child.
            if ((status.Permissions & OtherWriters) != 0 &&
                (status.Owner != 0 || (status.Permissions & UnixFileMode.StickyBit) == 0))
                return false;
        }
        return true;
    }

    private static string LauncherCommand(string directory, string key, string digest)
    {
        var path = Path.Combine(directory, LauncherName(key, digest));
        if (RequiresLauncher(path))
            throw new PlatformNotSupportedException("The Linux startup launcher directory must be representable by both desktop startup loaders.");
        return $"{QuoteExec("/bin/sh")} {QuoteExec(path)}";
    }

    private static string QuoteShellLiteral(string value) => "'" + value.Replace("'", "'\\''", StringComparison.Ordinal) + "'";

    private static string LauncherPrefix(string executable) => $"#!/bin/sh\nexec {QuoteShellLiteral(executable)}";

    private static string BuildLauncher(string executable, IReadOnlyList<string> arguments)
    {
        var script = new StringBuilder(LauncherPrefix(executable));
        foreach (var argument in arguments)
        {
            ValidateArgument(argument, script.Length);
            script.Append(' ').Append(QuoteShellLiteral(argument));
        }
        return script.Append('\n').ToString();
    }

    private static string QuoteExecToken(string value)
    {
        var token = new StringBuilder(value.Length + 2).Append('"');
        foreach (var character in value)
        {
            if (character is '"' or '`' or '$' or '\\') token.Append('\\');
            if (character == '%') token.Append('%');
            token.Append(character);
        }
        return EscapeValue(token.Append('"').ToString());
    }

    private static string EscapeValue(string value)
    {
        var encoded = new StringBuilder(value.Length);
        foreach (var c in value)
        {
            encoded.Append(c switch
            {
                '\\' => "\\\\", '\n' => "\\n", '\r' => "\\r", '\t' => "\\t", ' ' => "\\s",
                _ when char.IsControl(c) => "\\s", _ => c.ToString()
            });
        }
        return encoded.ToString();
    }

    [SupportedOSPlatform("linux")]
    private static string LaunchTarget(string? executable)
    {
        if (string.IsNullOrEmpty(executable) || !Path.IsPathFullyQualified(executable))
            throw new PlatformNotSupportedException("Startup requires an installed Linux apphost or AppImage.");
        var target = Path.GetFullPath(executable);
        var name = Path.GetFileName(target);
        var temp = Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.GetTempPath()));
        if (name.Equals("dotnet", StringComparison.OrdinalIgnoreCase) ||
            name.EndsWith(".dll", StringComparison.OrdinalIgnoreCase) ||
            // Rejects transient executable paths; creates no temporary file.
            target.StartsWith("/tmp/", StringComparison.Ordinal) || target.StartsWith("/var/tmp/", StringComparison.Ordinal) || // sonda-ignore: cs/public-tmp
            // Rejects transient executable paths; creates no temporary file.
            target.StartsWith("/run/", StringComparison.Ordinal) || target.StartsWith("/dev/shm/", StringComparison.Ordinal) || // sonda-ignore: cs/public-tmp
            (temp != "/" && target.StartsWith(temp + '/', StringComparison.Ordinal)) ||
            !LinuxFiles.TryRead(target, out var file) || !file.IsRegular ||
            // Tests execute bits of an existing file without changing permissions.
            (file.Permissions & (UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute)) == 0) // sonda-ignore: cs/world-permissions
            throw new PlatformNotSupportedException("Startup requires a stable executable Linux apphost or AppImage.");
        return target;
    }

    private static bool EntryExists(string path)
    {
        try { File.GetAttributes(path); return true; }
        catch (FileNotFoundException) { return false; }
        catch (DirectoryNotFoundException) { return false; }
    }

    [SupportedOSPlatform("linux")]
    private static Registration? ReadOwnedExec(string path, string target, string suffix,
        string directory, string key, out LinuxFileStatus status)
    {
        status = default;
        if (!EntryExists(path)) return null;
        var entry = ReadPrivate(path, out status);
        var nameEnd = entry.IndexOf('\n', Math.Min(Header.Length, entry.Length));
        if (!entry.StartsWith(Header, StringComparison.Ordinal) || nameEnd <= Header.Length ||
            entry.AsSpan(Header.Length, nameEnd - Header.Length).ContainsAny('\r', '\0') ||
            !entry.AsSpan(nameEnd).StartsWith("\nExec=", StringComparison.Ordinal))
            throw new IOException("The startup entry does not match this installation.");

        var execStart = nameEnd + "\nExec=".Length;
        var execEnd = entry.IndexOf('\n', execStart);
        if (execEnd <= execStart || !entry.AsSpan(execEnd).StartsWith(suffix, StringComparison.Ordinal))
            throw new IOException("The startup entry does not match this installation.");

        var command = entry.AsSpan(execStart, execEnd - execStart);
        var bodyEnd = execEnd + suffix.Length;
        if (command.SequenceEqual(target) && bodyEnd == entry.Length) return new(target, null);

        string? launcher = null;
        if (entry.AsSpan(bodyEnd).StartsWith(LauncherKey, StringComparison.Ordinal))
        {
            int separator = bodyEnd + LauncherKey.Length + 64;
            int launcherEnd = separator + 66;
            if (entry.Length < launcherEnd || entry[separator] != ':' || entry[launcherEnd - 1] != '\n' ||
                !entry.AsSpan(separator + 1, 64).SequenceEqual(Digest(target)))
                throw new IOException("The startup entry belongs to another installation.");
            launcher = entry.Substring(bodyEnd + LauncherKey.Length, 64);
            if (!launcher.All(character => character is >= '0' and <= '9' or >= 'A' and <= 'F') ||
                !command.SequenceEqual(LauncherCommand(directory, key, launcher)))
                throw new IOException("The startup entry does not reference its generated launcher.");
            bodyEnd = launcherEnd;
        }
        else if (command.Length <= target.Length || !command.StartsWith(target, StringComparison.Ordinal) ||
            command[target.Length] != ' ')
            throw new IOException("The startup entry does not match this installation.");

        // The digest identifies the generated content. Ownership additionally requires
        // the installation target, application key and private user-owned regular file.
        var digest = entry.AsSpan(bodyEnd);
        if (digest.Length != DigestKey.Length + 65 ||
            !digest.StartsWith(DigestKey, StringComparison.Ordinal) || digest[^1] != '\n' ||
            !digest[DigestKey.Length..^1].SequenceEqual(Digest(entry[..bodyEnd])))
            throw new IOException("The startup entry does not match this installation.");
        return new(command.ToString(), launcher);
    }

    [SupportedOSPlatform("linux")]
    private static string ReadPrivate(string path, out LinuxFileStatus status)
    {
        if (!LinuxFiles.TryRead(path, out status) || !status.IsRegular || status.Owner != LinuxFiles.EffectiveUser() ||
            (status.Permissions & OtherWriters) != 0)
            throw new IOException("The startup file must be a private user-owned regular file.");

        using var handle = Open(path);
        if (!LinuxFiles.TryRead(handle, out var actual) || !actual.SameContents(status))
            throw new IOException("The startup file changed during access.");
        using var stream = new FileStream(handle, FileAccess.Read);
        if (stream.Length is <= 0 or > MaxEntrySize) throw new IOException("Invalid startup file size.");
        var bytes = new byte[(int)stream.Length];
        stream.ReadExactly(bytes);
        return Utf8.GetString(bytes);
    }

    [SupportedOSPlatform("linux")]
    private static bool TryOwnedLauncher(string path, string digest, string executable, out LinuxFileStatus status)
    {
        try
        {
            var script = ReadPrivate(path, out status);
            var prefix = LauncherPrefix(executable);
            const UnixFileMode otherReaders = UnixFileMode.GroupRead | UnixFileMode.OtherRead; // sonda-ignore: cs/world-permissions -- Tests whether to reject a nonprivate launcher.
            return (status.Permissions & otherReaders) == 0 &&
                script.Length > prefix.Length && script.StartsWith(prefix, StringComparison.Ordinal) &&
                script[prefix.Length] is ' ' or '\n' && Digest(script) == digest;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or DecoderFallbackException)
        {
            status = default;
            return false;
        }
    }

    [SupportedOSPlatform("linux")]
    private static void RemoveOwnedLauncher(string path, string digest, string executable)
    {
        if (!TryOwnedLauncher(path, digest, executable, out var expected)) return;
        if (LinuxFiles.TryRead(path, out var current) && current.SameContents(expected))
        {
            try { File.Delete(path); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            { /* An unused launcher does not invalidate the current entry. */ }
        }
    }

    private static string Digest(string entry) => Convert.ToHexString(SHA256.HashData(Utf8.GetBytes(entry)));

    [SupportedOSPlatform("linux")]
    private static void EnsureUnchanged(string path, LinuxFileStatus expected)
    {
        if (!LinuxFiles.TryRead(path, out var current) || !current.SameContents(expected))
            throw new IOException("The startup entry changed during access.");
    }

    [SupportedOSPlatform("linux")]
    private static void Publish(string path, string entry, LinuxFileStatus? previous)
    {
        var bytes = Utf8.GetBytes(entry);
        if (bytes.Length > MaxEntrySize) throw new IOException("The startup entry is too large.");
        var temporary = $"{path}.{Guid.NewGuid():N}.tmp";
        using (var stream = new FileStream(temporary, new FileStreamOptions
        {
            Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None,
            UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite
        }))
        {
            try
            {
                stream.Write(bytes);
                stream.Flush(flushToDisk: true);
                if (previous is { } expected) EnsureUnchanged(path, expected);
                File.Move(temporary, path, overwrite: previous.HasValue);
            }
            finally { File.Delete(temporary); }
        }
    }

    private static SafeFileHandle Open(string path)
    {
        const int flags = 0x80000 | 0x800; // O_RDONLY | O_CLOEXEC | O_NONBLOCK
        var descriptor = OpenNative(path, flags);
        if (descriptor < 0) throw new IOException("Cannot open the startup file or directory.", new Win32Exception(Marshal.GetLastPInvokeError()));
        return new((nint)descriptor, ownsHandle: true);
    }

    private static void Lock(SafeFileHandle directory)
    {
        const int exclusiveNonblocking = 2 | 4; // LOCK_EX | LOCK_NB
        var deadline = Environment.TickCount64 + 250;
        do
        {
            if (Flock(directory, exclusiveNonblocking) == 0) return;
            var error = Marshal.GetLastPInvokeError();
            if (error is not (4 or 11)) // EINTR or EWOULDBLOCK
                throw new IOException("Cannot lock the startup directory.", new Win32Exception(error));
            Thread.Sleep(10);
        } while (Environment.TickCount64 < deadline);
        throw new IOException("The startup directory is busy. Retry the operation.");
    }

    [LibraryImport("libc", EntryPoint = "open", StringMarshalling = StringMarshalling.Utf8, SetLastError = true)]
    private static partial int OpenNative(string path, int flags);

    [LibraryImport("libc", EntryPoint = "flock", SetLastError = true)]
    private static partial int Flock(SafeFileHandle handle, int operation);
}
