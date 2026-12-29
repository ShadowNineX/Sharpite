using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using Microsoft.Win32.SafeHandles;
using Windows.Win32;
using Windows.Win32.Storage.FileSystem;

namespace Sharpite;

[SupportedOSPlatform("windows")]
internal sealed partial class WindowsProtectedBrokerLease : IDisposable
{
    internal const int MaximumWin32PathBuffer = 32768;
    private const int FileObject = 1;
    private const uint OwnerAndDacl = 5;
    private const uint PersistentAcls = 8;
    private const uint VolumeGuidPath = 1;
    private const string VolumePrefix = @"\\?\Volume{";
    private const string TrustedInstaller = "S-1-5-80-956008885-3418522649-1831038044-1853292631-2271478464";
    // Include generic write/all, security descriptor rights, delete and file/directory mutation rights.
    private const int MutationRights = 0x500d0156;
    // On the volume root, adding sibling files or directories does not alter our existing locked child.
    private const int VolumeRootAddRights = 0x6;
    private readonly DirectoryLease parents;
    private readonly FileStream broker;

    private WindowsProtectedBrokerLease(DirectoryLease parents, FileStream broker, string resolvedPath,
        uint volumeSerial, ulong fileIndex, WindowsMachineMsiUpdate.FileIdentity imageFile)
    {
        this.parents = parents;
        this.broker = broker;
        ResolvedPath = resolvedPath;
        VolumeSerial = volumeSerial;
        FileIndex = fileIndex;
        ImageFile = imageFile;
    }

    // Pass this resolved identity to any separate launch qualification. The DOS drive letter can be remapped.
    internal string ResolvedPath { get; }
    internal uint VolumeSerial { get; }
    internal ulong FileIndex { get; }
    // Pair this full file identity with ResolvedPath when building a peer expectation from this lease.
    internal WindowsMachineMsiUpdate.FileIdentity ImageFile { get; }

    // The calling app must get the pinned hash from protected machine provisioning before opening this lease.
    internal static WindowsProtectedBrokerLease OpenForInstalledBroker(string appId, ReadOnlySpan<byte> pinnedSha256)
    {
        if (!UpdateManifest.ValidId(appId)) throw Unprotected();
        var programFiles = ProgramFiles();
        var path = Path.Combine(programFiles, appId, WindowsMachineUpdatePolicy.BrokerExecutable);
        WindowsMachineUpdatePolicy.GetInstallDirectory(path, programFiles);
        return OpenProtectedFile(path, pinnedSha256);
    }

    internal static WindowsProtectedBrokerLease OpenProtectedFile(string path, ReadOnlySpan<byte> pinnedSha256)
    {
        if (!OperatingSystem.IsWindowsVersionAtLeast(10)) throw new PlatformNotSupportedException();
        if (pinnedSha256.Length != 32 || !IsCanonicalDrivePath(path) || Path.GetDirectoryName(path) is not { Length: > 3 } directory)
            throw Unprotected();

        var parents = OpenDirectoryChain(directory);
        try
        {
            var filePath = Path.Combine(parents.ResolvedPath, Path.GetFileName(path));
            var file = OpenFile(filePath);
            try
            {
                RequireSameResolvedPath(file.SafeFileHandle, filePath);
                RequireProtectedDescriptor(ReadDescriptor(file.SafeFileHandle), volumeRoot: false);
                if (!PInvoke.GetFileInformationByHandle(file.SafeFileHandle, out var identity) ||
                    !CryptographicOperations.FixedTimeEquals(SHA256.HashData(file), pinnedSha256))
                    throw Unprotected();
                return new(parents, file, filePath, identity.dwVolumeSerialNumber,
                    ((ulong)identity.nFileIndexHigh << 32) | identity.nFileIndexLow,
                    WindowsMachineMsiUpdate.FileIdentity.Read(file.SafeFileHandle));
            }
            catch
            {
                file.Dispose();
                throw;
            }
        }
        catch
        {
            parents.Dispose();
            throw;
        }
    }

    internal static DirectoryLease OpenApprovedProgramFiles()
    {
        if (!OperatingSystem.IsWindowsVersionAtLeast(10)) throw new PlatformNotSupportedException();
        return OpenDirectoryChain(ProgramFiles());
    }

    private static string ProgramFiles()
    {
        var wow64 = RuntimeInformation.ProcessArchitecture == Architecture.X86 && Environment.Is64BitOperatingSystem;
        return Environment.GetFolderPath(wow64 ? Environment.SpecialFolder.ProgramFilesX86 : Environment.SpecialFolder.ProgramFiles);
    }

    [SupportedOSPlatform("windows10.0")]
    private static DirectoryLease OpenDirectoryChain(string path)
    {
        if (!IsCanonicalDrivePath(path)) throw Unprotected();
        var components = path[3..].Split('\\');
        var parents = new List<SafeFileHandle>(components.Length + 1);
        try
        {
            var volume = OpenDirectory(path[..3], volumeRoot: true);
            parents.Add(volume);
            var resolved = ReadFinalPath(volume);
            if (!IsVolumeRoot(resolved) ||
                !GetVolumeInformationByHandle(volume, 0, 0, out _, out _, out var fileSystemFlags, 0, 0) ||
                (fileSystemFlags & PersistentAcls) == 0)
                throw Unprotected();
            foreach (var component in components)
            {
                resolved = Path.Combine(resolved, component);
                var directory = OpenDirectory(resolved, volumeRoot: false);
                parents.Add(directory);
                RequireSameResolvedPath(directory, resolved);
            }
            return new(resolved, parents);
        }
        catch
        {
            CloseParents(parents);
            throw;
        }
    }

    private static bool IsCanonicalDrivePath(string path) => path.Length >= 4 && char.IsAsciiLetter(path[0]) &&
        path.AsSpan(1).StartsWith(":\\", StringComparison.Ordinal) && path[3..].Split('\\').All(ValidComponent) &&
        string.Equals(path, Path.GetFullPath(path), StringComparison.Ordinal);

    private static bool ValidComponent(string name) => name is { Length: > 0 and <= 255 } && name[^1] is not ('.' or ' ') &&
        name.IndexOfAny(Path.GetInvalidFileNameChars()) < 0;

    private static bool IsVolumeRoot(ReadOnlySpan<char> root) => root.Length == VolumePrefix.Length + 38 &&
        root.StartsWith(VolumePrefix, StringComparison.OrdinalIgnoreCase) &&
        Guid.TryParseExact(root.Slice(VolumePrefix.Length, 36), "D", out _) && root.EndsWith("}\\", StringComparison.Ordinal);

    internal static bool IsCanonicalVolumePath(string path)
    {
        int volumeLength = VolumePrefix.Length + 38;
        return path.Length > volumeLength && IsVolumeRoot(path.AsSpan(0, volumeLength)) &&
            path[volumeLength..].Split('\\').All(ValidComponent);
    }

    internal sealed class DirectoryLease(string resolvedPath, List<SafeFileHandle> handles) : IDisposable
    {
        internal string ResolvedPath { get; } = resolvedPath;

        [SupportedOSPlatform("windows10.0")]
        internal SafeFileHandle OpenPrivateChild(string name, Action<RawSecurityDescriptor> requirePrivate)
        {
            if (!ValidComponent(name) || handles[^1].IsClosed) throw Unprotected();
            var path = Path.Combine(ResolvedPath, name);
            var directory = OpenDirectory(path, volumeRoot: false);
            try
            {
                RequireSameResolvedPath(directory, path);
                requirePrivate(ReadDescriptor(directory));
                return directory;
            }
            catch
            {
                directory.Dispose();
                throw;
            }
        }

        public void Dispose() => CloseParents(handles);
    }

    [SupportedOSPlatform("windows10.0")]
    private static SafeFileHandle OpenDirectory(string path, bool volumeRoot)
    {
        // List access participates in file sharing. Metadata access alone does not.
        var access = FILE_ACCESS_RIGHTS.FILE_LIST_DIRECTORY | FILE_ACCESS_RIGHTS.FILE_READ_ATTRIBUTES | FILE_ACCESS_RIGHTS.READ_CONTROL;
        var file = PInvoke.CreateFile(path, (uint)access,
            FILE_SHARE_MODE.FILE_SHARE_READ | FILE_SHARE_MODE.FILE_SHARE_WRITE, null, FILE_CREATION_DISPOSITION.OPEN_EXISTING,
            FILE_FLAGS_AND_ATTRIBUTES.FILE_FLAG_BACKUP_SEMANTICS | FILE_FLAGS_AND_ATTRIBUTES.FILE_FLAG_OPEN_REPARSE_POINT, null);
        try
        {
            if (file.IsInvalid || !PInvoke.GetFileInformationByHandle(file, out var info) ||
                ((FileAttributes)info.dwFileAttributes & (FileAttributes.Directory | FileAttributes.ReparsePoint | FileAttributes.Device)) !=
                FileAttributes.Directory)
                throw Unprotected();
            RequireProtectedDescriptor(ReadDescriptor(file), volumeRoot);
            return file;
        }
        catch
        {
            file.Dispose();
            throw;
        }
    }

    [SupportedOSPlatform("windows10.0")]
    private static FileStream OpenFile(string path)
    {
        var file = PInvoke.CreateFile(path, (uint)FILE_ACCESS_RIGHTS.FILE_GENERIC_READ, FILE_SHARE_MODE.FILE_SHARE_READ,
            null, FILE_CREATION_DISPOSITION.OPEN_EXISTING,
            FILE_FLAGS_AND_ATTRIBUTES.FILE_FLAG_OPEN_REPARSE_POINT | FILE_FLAGS_AND_ATTRIBUTES.FILE_FLAG_SEQUENTIAL_SCAN, null);
        try
        {
            if (file.IsInvalid || !Native.IsSingleLinkFile(file)) throw Unprotected();
            return new FileStream(file, FileAccess.Read);
        }
        catch
        {
            file.Dispose();
            throw;
        }
    }

    private static void RequireSameResolvedPath(SafeFileHandle file, string expected)
    {
        if (!string.Equals(ReadFinalPath(file), expected, StringComparison.OrdinalIgnoreCase)) throw Unprotected();
    }

    internal static unsafe string ReadFinalPath(SafeFileHandle file) // sonda-ignore: cs/unsafe-code -- Win32 writes synchronously to a pinned, bounded path buffer.
    {
        Span<char> buffer = stackalloc char[512];
        while (true)
        {
            uint length;
            fixed (char* output = buffer)
                length = GetFinalPathNameByHandle(file, output, (uint)buffer.Length, VolumeGuidPath);
            if (length == 0) throw Unprotected();
            if (length < buffer.Length) return new string(buffer[..(int)length]);
            // A buffer-too-small result is the required capacity, including the terminating null.
            if (length <= buffer.Length || length > MaximumWin32PathBuffer) throw Unprotected();
            buffer = new char[length];
        }
    }

    internal static RawSecurityDescriptor ReadDescriptor(SafeFileHandle file)
    {
        var result = GetSecurityInfo(file, FileObject, OwnerAndDacl, 0, 0, 0, 0, out var descriptor);
        try
        {
            if (result != 0 || descriptor == 0) throw Unprotected();
            var length = GetSecurityDescriptorLength(descriptor);
            if (length is 0 or > 65536) throw Unprotected();
            var data = new byte[length];
            Marshal.Copy(descriptor, data, 0, data.Length);
            return new RawSecurityDescriptor(data, 0);
        }
        finally { if (descriptor != 0) LocalFree(descriptor); }
    }

    internal static void RequireProtectedDescriptor(RawSecurityDescriptor descriptor, bool volumeRoot)
    {
        if (descriptor.Owner is not { } owner || !Privileged(owner) || descriptor.DiscretionaryAcl is not { } acl)
            throw Unprotected();
        var mutation = volumeRoot ? MutationRights & ~VolumeRootAddRights : MutationRights;
        foreach (GenericAce ace in acl)
        {
            if (ace.AceFlags.HasFlag(AceFlags.InheritOnly)) continue;
            if (ace is not QualifiedAce qualified ||
                (qualified.AceQualifier != AceQualifier.AccessDenied &&
                    (qualified.AccessMask & mutation) != 0 && !Privileged(qualified.SecurityIdentifier)))
                throw Unprotected();
        }
    }

    private static bool Privileged(SecurityIdentifier sid) =>
        sid.IsWellKnown(WellKnownSidType.LocalSystemSid) || sid.IsWellKnown(WellKnownSidType.BuiltinAdministratorsSid) ||
        sid.Value == TrustedInstaller;

    private static void CloseParents(List<SafeFileHandle> handles)
    {
        for (var index = handles.Count - 1; index >= 0; index--) handles[index].Dispose();
    }

    private static InvalidDataException Unprotected() => new("Could not verify the protected Windows broker file or path.");

    public void Dispose()
    {
        broker.Dispose();
        parents.Dispose();
    }

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [LibraryImport("advapi32.dll")]
    private static partial uint GetSecurityInfo(SafeFileHandle file, int objectType, uint scope, nint owner,
        nint group, nint dacl, nint sacl, out nint descriptor);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [LibraryImport("advapi32.dll")]
    private static partial uint GetSecurityDescriptorLength(nint descriptor);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [LibraryImport("kernel32.dll")]
    private static partial nint LocalFree(nint allocation);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [LibraryImport("kernel32.dll", EntryPoint = "GetFinalPathNameByHandleW")]
    private static unsafe partial uint GetFinalPathNameByHandle(SafeFileHandle file, char* path, uint length, uint flags); // sonda-ignore: cs/unsafe-code -- The native path API requires an output pointer and character capacity.

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [LibraryImport("kernel32.dll", EntryPoint = "GetVolumeInformationByHandleW")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetVolumeInformationByHandle(SafeFileHandle file, nint name, uint nameLength, out uint serial,
        out uint maxComponentLength, out uint flags, nint fileSystemName, uint fileSystemNameLength);
}
