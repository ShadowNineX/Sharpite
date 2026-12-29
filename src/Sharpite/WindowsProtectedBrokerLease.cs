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
    private readonly List<SafeFileHandle> parents;
    private readonly FileStream broker;

    private WindowsProtectedBrokerLease(List<SafeFileHandle> parents, FileStream broker, string resolvedPath,
        uint volumeSerial, ulong fileIndex)
    {
        this.parents = parents;
        this.broker = broker;
        ResolvedPath = resolvedPath;
        VolumeSerial = volumeSerial;
        FileIndex = fileIndex;
    }

    // Pass this resolved identity to any separate launch qualification. The DOS drive letter can be remapped.
    internal string ResolvedPath { get; }
    internal uint VolumeSerial { get; }
    internal ulong FileIndex { get; }

    // The calling app must get the pinned hash from protected machine provisioning before opening this lease.
    internal static WindowsProtectedBrokerLease OpenForInstalledBroker(string appId, ReadOnlySpan<byte> pinnedSha256)
    {
        if (!UpdateManifest.ValidId(appId)) throw Unprotected();
        var wow64 = RuntimeInformation.ProcessArchitecture == Architecture.X86 && Environment.Is64BitOperatingSystem;
        var programFiles = Environment.GetFolderPath(wow64
            ? Environment.SpecialFolder.ProgramFilesX86
            : Environment.SpecialFolder.ProgramFiles);
        var path = Path.Combine(programFiles, appId, WindowsMachineUpdatePolicy.BrokerExecutable);
        WindowsMachineUpdatePolicy.GetInstallDirectory(path, programFiles);
        return OpenProtectedFile(path, pinnedSha256);
    }

    internal static WindowsProtectedBrokerLease OpenProtectedFile(string path, ReadOnlySpan<byte> pinnedSha256)
    {
        if (!OperatingSystem.IsWindowsVersionAtLeast(10)) throw new PlatformNotSupportedException();
        if (pinnedSha256.Length != 32 || path.Length < 4 || !char.IsAsciiLetter(path[0]) ||
            !path.AsSpan(1).StartsWith(":\\", StringComparison.Ordinal) || path.AsSpan(2).Contains(':') ||
            !string.Equals(path, Path.GetFullPath(path), StringComparison.Ordinal))
            throw Unprotected();
        var components = path[3..].Split('\\');
        if (components.Length < 2 || components.Any(component => component.Length == 0)) throw Unprotected();

        var parents = new List<SafeFileHandle>(components.Length);
        try
        {
            var volume = OpenDirectory(path[..3], volumeRoot: true);
            parents.Add(volume);
            var resolved = ReadFinalPath(volume);
            if (!resolved.StartsWith(VolumePrefix, StringComparison.OrdinalIgnoreCase) ||
                resolved.Length != VolumePrefix.Length + 38 ||
                !Guid.TryParseExact(resolved.AsSpan(VolumePrefix.Length, 36), "D", out _) ||
                !resolved.EndsWith("}\\", StringComparison.Ordinal) ||
                !GetVolumeInformationByHandle(volume, 0, 0, out _, out _, out var fileSystemFlags, 0, 0) ||
                (fileSystemFlags & PersistentAcls) == 0)
                throw Unprotected();
            foreach (var component in components[..^1])
            {
                resolved = Path.Combine(resolved, component);
                var directory = OpenDirectory(resolved, volumeRoot: false);
                parents.Add(directory);
                RequireSameResolvedPath(directory, resolved);
            }

            var filePath = Path.Combine(resolved, components[^1]);
            var file = OpenFile(filePath);
            try
            {
                RequireSameResolvedPath(file.SafeFileHandle, filePath);
                RequireProtectedDescriptor(ReadDescriptor(file.SafeFileHandle), volumeRoot: false);
                if (!PInvoke.GetFileInformationByHandle(file.SafeFileHandle, out var identity) ||
                    !CryptographicOperations.FixedTimeEquals(SHA256.HashData(file), pinnedSha256))
                    throw Unprotected();
                return new(parents, file, filePath, identity.dwVolumeSerialNumber,
                    ((ulong)identity.nFileIndexHigh << 32) | identity.nFileIndexLow);
            }
            catch
            {
                file.Dispose();
                throw;
            }
        }
        catch
        {
            CloseParents(parents);
            throw;
        }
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

    private static unsafe string ReadFinalPath(SafeFileHandle file) // sonda-ignore: cs/unsafe-code -- Win32 writes synchronously to a pinned, bounded path buffer.
    {
        Span<char> buffer = stackalloc char[512];
        fixed (char* output = buffer)
        {
            var length = GetFinalPathNameByHandle(file, output, (uint)buffer.Length, VolumeGuidPath);
            if (length == 0 || length >= buffer.Length) throw Unprotected();
            return new string(buffer[..(int)length]);
        }
    }

    private static RawSecurityDescriptor ReadDescriptor(SafeFileHandle file)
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
        CloseParents(parents);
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
