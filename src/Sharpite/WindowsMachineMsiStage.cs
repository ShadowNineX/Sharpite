using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;
using Microsoft.Win32.SafeHandles;
using Windows.Win32.Storage.FileSystem;

namespace Sharpite;

[SupportedOSPlatform("windows")]
internal sealed partial class WindowsMachineMsiStage : IDisposable
{
    private const string DirectorySecurity = "O:BAD:P(A;OICI;FA;;;BA)(A;OICI;FA;;;SY)";
    private const string FileSecurity = "O:BAD:P(A;;FA;;;BA)(A;;FA;;;SY)";
    private const string PackageName = "package.msi";
    private const int FileAllAccess = 0x1f01ff;
    private const int CopyBufferLength = 64 * 1024;
    private readonly WindowsProtectedBrokerLease.DirectoryLease root;
    private readonly string name;
    private readonly string stagePath;
    private SafeFileHandle? directoryLease;
    private WindowsMachineMsiUpdate? verifiedPackage;
    private bool createdDirectory;
    private bool createdPackage;
    private int disposed;

    private WindowsMachineMsiStage(WindowsProtectedBrokerLease.DirectoryLease root)
    {
        this.root = root;
        name = $"Sharpite.Update.{Guid.NewGuid():N}";
        stagePath = Path.Combine(root.ResolvedPath, name);
    }

    private string PackagePath => Path.Combine(stagePath, PackageName);

    internal string VerifiedPath => Volatile.Read(ref disposed) == 0 && verifiedPackage is { } package
        ? package.Path
        : throw new ObjectDisposedException(nameof(WindowsMachineMsiStage));

    // The broker provides a stream scoped to the current request. It must reach EOF at the end of its frame.
    internal static async Task<WindowsMachineMsiStage> CreateAsync(WindowsMachineUpdatePolicy policy,
        ReadOnlyMemory<byte> signedEnvelope, Stream packageSource, CancellationToken token)
    {
        if (!OperatingSystem.IsWindowsVersionAtLeast(10)) throw new PlatformNotSupportedException();
        token.ThrowIfCancellationRequested();
        var request = WindowsMachineMsiUpdate.VerifiedRequest.Authenticate(policy, signedEnvelope.Span);
        var staging = new WindowsMachineMsiStage(WindowsProtectedBrokerLease.OpenApprovedProgramFiles());
        try
        {
            staging.CreateDirectory();
            var identity = await staging.CopyPackageAsync(request, packageSource, token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            staging.verifiedPackage = WindowsMachineMsiUpdate.OpenVerified(request, staging.PackagePath);
            if (identity != staging.verifiedPackage.Identity)
                throw new InvalidDataException("The protected MSI changed while it was prepared for validation.");
            token.ThrowIfCancellationRequested();
            return staging;
        }
        catch (Exception failure)
        {
            try { staging.Dispose(); }
            catch (Exception cleanup) when (cleanup is IOException or UnauthorizedAccessException)
            {
                throw new AggregateException("Machine MSI staging failed and its private stage could not be removed.", failure, cleanup);
            }
            throw;
        }
    }

    [SupportedOSPlatform("windows10.0")]
    private void CreateDirectory()
    {
        var security = ReadSecurity(DirectorySecurity);
        try
        {
            if (!CreateDirectoryWithSecurity(stagePath, in security)) throw new IOException("Could not create a private machine MSI stage.");
            createdDirectory = true;
        }
        finally { LocalFree(security.Descriptor); }
        directoryLease = root.OpenPrivateChild(name, static descriptor => RequirePrivateDescriptor(descriptor, directory: true));
    }

    [SupportedOSPlatform("windows10.0")]
    private async Task<WindowsMachineMsiUpdate.FileIdentity> CopyPackageAsync(WindowsMachineMsiUpdate.VerifiedRequest request,
        Stream source, CancellationToken token)
    {
        var security = ReadSecurity(FileSecurity);
        SafeFileHandle handle;
        try
        {
            var flags = FILE_FLAGS_AND_ATTRIBUTES.FILE_FLAG_OPEN_REPARSE_POINT | FILE_FLAGS_AND_ATTRIBUTES.FILE_FLAG_OVERLAPPED |
                FILE_FLAGS_AND_ATTRIBUTES.FILE_FLAG_SEQUENTIAL_SCAN;
            var access = FILE_ACCESS_RIGHTS.FILE_GENERIC_WRITE | FILE_ACCESS_RIGHTS.FILE_READ_ATTRIBUTES;
            handle = CreatePackageFile(PackagePath, (uint)access, 0, in security,
                (uint)FILE_CREATION_DISPOSITION.CREATE_NEW, (uint)flags, 0);
        }
        finally { LocalFree(security.Descriptor); }
        using (handle)
        {
            if (handle.IsInvalid) throw new IOException("Could not create a private machine update package.");
            createdPackage = true;
            if (!Native.IsSingleLinkFile(handle)) throw new IOException("Expected a regular machine update package.");
            RequirePrivateDescriptor(WindowsProtectedBrokerLease.ReadDescriptor(handle), directory: false);
            await using var target = new FileStream(handle, FileAccess.Write, CopyBufferLength, isAsync: true);
            await CopyExactAsync(source, target, request.Size, token).ConfigureAwait(false);
            await target.FlushAsync(token).ConfigureAwait(false);
            return WindowsMachineMsiUpdate.FileIdentity.Read(handle);
        }
    }

    internal static async Task CopyExactAsync(Stream source, Stream target, long size, CancellationToken token)
    {
        if (size <= 0) throw new InvalidDataException("Invalid signed machine update package size.");
        var buffer = new byte[CopyBufferLength];
        while (size != 0)
        {
            int requested = (int)Math.Min(size, buffer.Length);
            var count = await source.ReadAsync(buffer.AsMemory(0, requested), token).ConfigureAwait(false);
            if (count <= 0 || count > requested) throw new InvalidDataException("The machine update package has the wrong signed size.");
            await target.WriteAsync(buffer.AsMemory(0, count), token).ConfigureAwait(false);
            size -= count;
        }
        if (await source.ReadAsync(buffer.AsMemory(0, 1), token).ConfigureAwait(false) != 0)
            throw new InvalidDataException("The machine update package has the wrong signed size.");
    }

    internal static void RequirePrivateDescriptor(RawSecurityDescriptor descriptor, bool directory)
    {
        if (descriptor.Owner is not { } owner || !owner.IsWellKnown(WellKnownSidType.BuiltinAdministratorsSid) ||
            !descriptor.ControlFlags.HasFlag(ControlFlags.DiscretionaryAclProtected) || descriptor.DiscretionaryAcl is not { Count: 2 } acl)
            throw Unprotected();
        var flags = directory ? AceFlags.ContainerInherit | AceFlags.ObjectInherit : AceFlags.None;
        bool administrators = false;
        bool system = false;
        foreach (GenericAce ace in acl)
        {
            if (ace is not CommonAce { AceQualifier: AceQualifier.AccessAllowed, AccessMask: FileAllAccess, IsCallback: false } rule ||
                rule.AceFlags != flags)
                throw Unprotected();
            administrators |= rule.SecurityIdentifier.IsWellKnown(WellKnownSidType.BuiltinAdministratorsSid);
            system |= rule.SecurityIdentifier.IsWellKnown(WellKnownSidType.LocalSystemSid);
        }
        if (!administrators || !system) throw Unprotected();
    }

    private static SecurityAttributes ReadSecurity(string sddl)
    {
        if (!ConvertSecurity(sddl, 1, out var output, out _)) throw Unprotected();
        return new SecurityAttributes { Length = (uint)Marshal.SizeOf<SecurityAttributes>(), Descriptor = output };
    }

    private static InvalidDataException Unprotected() => new("The machine update stage must be owned and writable only by Administrators and SYSTEM.");

    public void Dispose()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0) return;
        try
        {
            try
            {
                verifiedPackage?.Dispose();
                if (createdPackage) File.Delete(PackagePath);
            }
            finally { directoryLease?.Dispose(); }
            // Delete only the now-empty directory. An unexpected file is left for diagnosis.
            if (createdDirectory) Directory.Delete(stagePath);
        }
        finally { root.Dispose(); }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SecurityAttributes
    {
        internal uint Length;
        internal nint Descriptor;
        internal int InheritHandle;
    }

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [LibraryImport("advapi32.dll", EntryPoint = "ConvertStringSecurityDescriptorToSecurityDescriptorW", StringMarshalling = StringMarshalling.Utf16)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool ConvertSecurity(string descriptor, uint revision, out nint output, out uint size);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [LibraryImport("kernel32.dll", EntryPoint = "CreateDirectoryW", StringMarshalling = StringMarshalling.Utf16)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CreateDirectoryWithSecurity(string path, in SecurityAttributes security);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [LibraryImport("kernel32.dll", EntryPoint = "CreateFileW", StringMarshalling = StringMarshalling.Utf16)]
    private static partial SafeFileHandle CreatePackageFile(string path, uint access, uint share, in SecurityAttributes security,
        uint disposition, uint flags, nint template);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [LibraryImport("kernel32.dll")]
    private static partial nint LocalFree(nint allocation);
}
