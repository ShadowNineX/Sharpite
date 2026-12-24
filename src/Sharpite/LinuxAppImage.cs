using System.Buffers.Binary;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Microsoft.Win32.SafeHandles;

namespace Sharpite;

[SupportedOSPlatform("linux")]
internal sealed record LinuxAppImage(string Path, string Directory, string Target, LinuxFileStatus File, LinuxFileStatus Parent)
{
    // Mask rejects group/other writable paths, not a permission grant.
    private const UnixFileMode OtherWriters = UnixFileMode.GroupWrite | UnixFileMode.OtherWrite; // sonda-ignore: cs/world-permissions
    private const UnixFileMode Privileged = UnixFileMode.SetUser | UnixFileMode.SetGroup | UnixFileMode.StickyBit;

    internal static LinuxAppImage? Capture(string path, string directory)
    {
        var target = RuntimeInformation.ProcessArchitecture switch
        {
            Architecture.X64 => "linux-x64-appimage",
            Architecture.Arm64 => "linux-arm64-appimage",
            _ => null
        };
        var parentPath = System.IO.Path.GetDirectoryName(path);
        if (target is null || parentPath is null) return null;
        try
        {
            var user = LinuxFiles.EffectiveUser();
            if (!LinuxFiles.TryRead(path, out var file) || !LinuxFiles.TryRead(parentPath, out var parent) ||
                !file.IsRegular || file.Owner != user || !parent.IsDirectory || parent.Owner != user ||
                (file.Permissions & (OtherWriters | Privileged | UnixFileMode.UserExecute)) != UnixFileMode.UserExecute ||
                (parent.Permissions & (OtherWriters | UnixFileMode.UserWrite | UnixFileMode.UserExecute)) !=
                    (UnixFileMode.UserWrite | UnixFileMode.UserExecute))
                return null;
            return new(path, directory, target, file, parent);
        }
        catch (EntryPointNotFoundException) { return null; }
        catch (DllNotFoundException) { return null; }
    }

    internal void RequireUnchanged()
    {
        var parent = System.IO.Path.GetDirectoryName(Path)!;
        if (!LinuxFiles.TryRead(parent, out var directory) || !directory.SameIdentity(Parent) ||
            directory.Mode != Parent.Mode || directory.Owner != Parent.Owner ||
            !LinuxFiles.TryRead(Path, out var image) || !image.SameContents(File))
            throw new IOException("The AppImage or its directory changed since launch. Restart into the installed version before updating.");
    }

    internal void VerifyFormat(Stream stream)
    {
        Span<byte> header = stackalloc byte[20];
        if (stream.ReadAtLeast(header, header.Length, false) != header.Length ||
            !header[..6].SequenceEqual("\u007fELF\u0002\u0001"u8) || !header.Slice(8, 3).SequenceEqual("AI\u0002"u8) ||
            BinaryPrimitives.ReadUInt16LittleEndian(header[16..]) is not (2 or 3) ||
            BinaryPrimitives.ReadUInt16LittleEndian(header[18..]) != (Target == "linux-x64-appimage" ? 62 : 183))
            throw new InvalidDataException($"The package must be a type 2 AppImage for {Target}.");
    }
}

// Linux's UAPI statx buffer uses fixed-width fields and a 256 byte layout on both desktop architectures.
[StructLayout(LayoutKind.Explicit, Size = 256)]
internal struct LinuxFileStatus
{
    [FieldOffset(0x00)] internal uint Mask;
    [FieldOffset(0x14)] internal uint Owner;
    [FieldOffset(0x1c)] internal ushort Mode;
    [FieldOffset(0x20)] private ulong inode;
    [FieldOffset(0x28)] private ulong size;
    [FieldOffset(0x70)] private long modifiedSeconds;
    [FieldOffset(0x78)] private uint modifiedNanoseconds;
    [FieldOffset(0x88)] private uint deviceMajor;
    [FieldOffset(0x8c)] private uint deviceMinor;

    internal readonly UnixFileMode Permissions => (UnixFileMode)(Mode & 0x0fff);
    internal readonly bool IsRegular => (Mode & 0xf000) == 0x8000;
    internal readonly bool IsDirectory => (Mode & 0xf000) == 0x4000;
    internal readonly bool SameIdentity(LinuxFileStatus other) => inode == other.inode &&
        deviceMajor == other.deviceMajor && deviceMinor == other.deviceMinor;
    internal readonly bool SameContents(LinuxFileStatus other) => SameIdentity(other) && Mode == other.Mode &&
        Owner == other.Owner && size == other.size &&
        modifiedSeconds == other.modifiedSeconds && modifiedNanoseconds == other.modifiedNanoseconds;
}

[SupportedOSPlatform("linux")]
internal static partial class LinuxFiles
{
    private const int CurrentDirectory = -100;             // AT_FDCWD
    private const int NoFollow = 0x100, ByHandle = 0x1000;  // AT_SYMLINK_NOFOLLOW, AT_EMPTY_PATH
    private const uint RequiredFields = 0x34b;            // STATX_TYPE | MODE | UID | MTIME | INO | SIZE
    private const int ExclusiveNonblocking = 2 | 4;        // LOCK_EX | LOCK_NB

    [LibraryImport("libc", EntryPoint = "statx", StringMarshalling = StringMarshalling.Utf8)]
    private static partial int Stat(int directory, string path, int flags, uint mask, out LinuxFileStatus status);

    [LibraryImport("libc", EntryPoint = "statx", StringMarshalling = StringMarshalling.Utf8)]
    private static partial int Stat(SafeFileHandle directory, string path, int flags, uint mask, out LinuxFileStatus status);

    [LibraryImport("libc", EntryPoint = "geteuid")]
    internal static partial uint EffectiveUser();

    [LibraryImport("libc", EntryPoint = "flock", SetLastError = true)]
    private static partial int Lock(SafeFileHandle file, int operation);

    [LibraryImport("libc", EntryPoint = "rename", StringMarshalling = StringMarshalling.Utf8, SetLastError = true)]
    private static partial int Rename(string source, string destination);

    internal static bool TryRead(string path, out LinuxFileStatus status) =>
        Stat(CurrentDirectory, path, NoFollow, RequiredFields, out status) == 0 && (status.Mask & RequiredFields) == RequiredFields;

    internal static bool TryRead(SafeFileHandle file, out LinuxFileStatus status) =>
        Stat(file, "", ByHandle, RequiredFields, out status) == 0 && (status.Mask & RequiredFields) == RequiredFields;

    internal static void LockImage(SafeFileHandle file)
    {
        if (Lock(file, ExclusiveNonblocking) != 0)
            throw new IOException("Could not lock the installed AppImage for an update.", new Win32Exception(Marshal.GetLastPInvokeError()));
    }

    internal static void Replace(string source, string destination)
    {
        if (Rename(source, destination) != 0)
            throw new IOException("Could not atomically replace the installed AppImage.", new Win32Exception(Marshal.GetLastPInvokeError()));
    }
}
