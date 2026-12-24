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
    private const int MaxEntrySize = 64 * 1024;
    // Mask rejects group/other writable startup entries.
    private const UnixFileMode OtherWriters = UnixFileMode.GroupWrite | UnixFileMode.OtherWrite; // sonda-ignore: cs/world-permissions
    private static readonly UTF8Encoding Utf8 = new(false, true);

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
        var target = QuoteExec(LaunchTarget(executable));
        var key = SharpiteApp.StorageKey(appId);
        var suffix = $"\nTerminal=false\nX-Sharpite-Owner={key}\n";

        try
        {
            var command = mode == 1 ? BuildExec(target, arguments) : null;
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
                var path = $"/proc/self/fd/{directoryHandle.DangerousGetHandle().ToInt64()}/Sharpite-{key}.desktop"; // sonda-ignore: cs/dangerous-get-handle
                var previous = ReadOwnedExec(path, target, suffix, out var status);
                if (mode == 0 && previous is not null)
                {
                    EnsureUnchanged(path, status);
                    File.Delete(path);
                    return false;
                }
                if (command is null) return previous is not null;

                if (string.Equals(previous, command, StringComparison.Ordinal)) return true;

                var display = string.IsNullOrWhiteSpace(name) ? appId : name;
                var entry = $"{Header}{EscapeValue(display)}\nExec={command}{suffix}";
                if (arguments.Count != 0) entry += $"{DigestKey}{Digest(entry)}\n";
                Publish(path, entry, previous is null ? null : status);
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
            if (argument.Length > MaxEntrySize || command.Length > MaxEntrySize)
                throw new IOException("The startup entry is too large.");
            // systemd's XDG generator cannot preserve these escapes from a desktop entry's Exec line.
            if (argument.IndexOfAny(['\\', '$', '`']) >= 0)
                throw new ArgumentException("Linux startup arguments cannot contain a backslash, dollar sign or backtick.", nameof(arguments));
            if (argument.Any(character => char.IsControl(character) && character is not ('\n' or '\r' or '\t')))
                throw new ArgumentException("The Linux startup argument contains an unsupported control character.", nameof(arguments));
            command.Append(' ').Append(QuoteExecToken(argument));
        }
        return command.ToString();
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
    private static string? ReadOwnedExec(string path, string target, string suffix, out LinuxFileStatus status)
    {
        status = default;
        if (!EntryExists(path)) return null;
        if (!LinuxFiles.TryRead(path, out status) || !status.IsRegular || status.Owner != LinuxFiles.EffectiveUser() ||
            (status.Permissions & OtherWriters) != 0)
            throw new IOException("The startup entry must be a private user-owned regular file.");

        using var handle = Open(path);
        if (!LinuxFiles.TryRead(handle, out var actual) || !actual.SameContents(status))
            throw new IOException("The startup entry changed during access.");
        using var stream = new FileStream(handle, FileAccess.Read);
        if (stream.Length is <= 0 or > MaxEntrySize) throw new IOException("Invalid startup entry size.");
        var bytes = new byte[(int)stream.Length];
        stream.ReadExactly(bytes);
        var entry = Utf8.GetString(bytes);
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
        if (command.SequenceEqual(target) && bodyEnd == entry.Length) return target;

        // The digest detects edits to a generated entry. Ownership also requires the same installed
        // path, application key and private file, and never depends on the new argument list.
        var digest = entry.AsSpan(bodyEnd);
        if (command.Length <= target.Length || !command.StartsWith(target, StringComparison.Ordinal) ||
            command[target.Length] != ' ' || digest.Length != DigestKey.Length + 65 ||
            !digest.StartsWith(DigestKey, StringComparison.Ordinal) || digest[^1] != '\n' ||
            !digest[DigestKey.Length..^1].SequenceEqual(Digest(entry[..bodyEnd])))
            throw new IOException("The startup entry does not match this installation.");
        return command.ToString();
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
