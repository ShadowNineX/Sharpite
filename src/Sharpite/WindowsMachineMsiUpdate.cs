using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using Microsoft.Win32.SafeHandles;
using Windows.Win32;
using Windows.Win32.Storage.FileSystem;

namespace Sharpite;

// Invoke only on a stage whose parent path is protected and kept stable by the machine broker.
[SupportedOSPlatform("windows")]
internal sealed partial class WindowsMachineMsiUpdate : IDisposable
{
    private const int NoMoreItems = 259;
    private const uint TemplateSummary = 7;
    private const uint WordCountSummary = 15;
    private const uint VariantInt32 = 3;
    private const uint VariantString = 30;
    private const int SummaryCompressed = 2;
    private const int SummaryAdministrativeImage = 4;
    private const int SummaryDoesNotRequireElevation = 8;
    private const int FileNoncompressed = 8192;
    private const int NullInteger = int.MinValue;
    private const int MaximumMetadataCharacters = 255;
    private const int MaximumMediaRows = 32767;
    private const int MaximumPackageRows = 1_000_000;
    private const int CabinetHeaderLength = 36;
    private const int CabinetContinuationFlags = 3;
    private readonly FileStream lease;

    private WindowsMachineMsiUpdate(string path, FileStream lease, FileIdentity identity)
    {
        Path = path;
        this.lease = lease;
        Identity = identity;
    }

    internal string Path { get; }
    internal FileIdentity Identity { get; }

    internal readonly record struct FileIdentity(ulong VolumeSerial, ulong IndexLow, ulong IndexHigh)
    {
        internal static FileIdentity Read(SafeFileHandle file)
        {
            const int fileIdInfo = 18;
            if (!GetFileInformationByHandleEx(file, fileIdInfo, out var information, (uint)Marshal.SizeOf<NativeFileIdInfo>()))
                throw new IOException("Could not read the protected MSI file identity.");
            return new(information.VolumeSerial, information.IndexLow, information.IndexHigh);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeFileIdInfo
    {
        internal ulong VolumeSerial;
        internal ulong IndexLow;
        internal ulong IndexHigh;
    }

    internal static WindowsMachineMsiUpdate OpenVerified(WindowsMachineUpdatePolicy policy, string protectedPackagePath,
        ReadOnlySpan<byte> signedEnvelope) => OpenVerified(VerifiedRequest.Authenticate(policy, signedEnvelope), protectedPackagePath);

    internal sealed class VerifiedRequest
    {
        private VerifiedRequest(UpdateManifest release, Guid family, string platform)
        {
            Size = release.Size;
            Version = release.Version;
            Digest = release.Sha256;
            Family = family;
            Platform = platform;
        }

        internal long Size { get; }
        internal string Version { get; }
        internal string Digest { get; }
        internal Guid Family { get; }
        internal string Platform { get; }

        internal static VerifiedRequest Authenticate(WindowsMachineUpdatePolicy policy, ReadOnlySpan<byte> signedEnvelope)
        {
            if (policy.PackageKind != WindowsInstallerKind.Msi || !Guid.TryParseExact(policy.PackageFamily, "D", out var family) ||
                family == Guid.Empty)
                throw new InvalidDataException("The machine update policy must pin an MSI UpgradeCode.");
            var release = policy.VerifyRelease(signedEnvelope);
            if (!IsProductVersion(release.Version))
                throw new InvalidDataException("An MSI update needs a three-part numeric release version within Windows Installer limits.");
            var platform = policy.Target switch
            {
                "win-x86-machine-msi" => "Intel",
                "win-x64-machine-msi" => "x64",
                "win-arm64-machine-msi" => "Arm64",
                _ => throw new InvalidDataException("The machine update policy does not pin a supported MSI platform.")
            };
            return new(release, family, platform);
        }
    }

    internal static WindowsMachineMsiUpdate OpenVerified(VerifiedRequest request, string protectedPackagePath)
    {
        if (!OperatingSystem.IsWindowsVersionAtLeast(10)) throw new PlatformNotSupportedException();
        RequireLocalPackagePath(protectedPackagePath);
        var handle = PInvoke.CreateFile(protectedPackagePath, (uint)FILE_ACCESS_RIGHTS.FILE_GENERIC_READ,
            FILE_SHARE_MODE.FILE_SHARE_READ, null, FILE_CREATION_DISPOSITION.OPEN_EXISTING,
            FILE_FLAGS_AND_ATTRIBUTES.FILE_FLAG_OPEN_REPARSE_POINT | FILE_FLAGS_AND_ATTRIBUTES.FILE_FLAG_SEQUENTIAL_SCAN, null);
        try
        {
            if (handle.IsInvalid || !Native.IsSingleLinkFile(handle))
                throw new IOException("Could not acquire a protected read lease on the staged MSI.");
            var file = new FileStream(handle, FileAccess.Read);
            try
            {
                if (file.Length != request.Size || !CryptographicOperations.FixedTimeEquals(
                        SHA256.HashData(file), Convert.FromHexString(request.Digest)))
                    throw new InvalidDataException("The staged MSI does not match the signed release.");
                VerifyDatabase(protectedPackagePath, request.Family, request.Platform, request.Version);
                return new WindowsMachineMsiUpdate(protectedPackagePath, file, FileIdentity.Read(file.SafeFileHandle));
            }
            catch
            {
                file.Dispose();
                throw;
            }
        }
        catch
        {
            handle.Dispose();
            throw;
        }
    }

    private static void RequireLocalPackagePath(string path)
    {
        var fixedDrive = path.Length >= 7 && char.IsAsciiLetter(path[0]) && path.AsSpan(1).StartsWith(":\\", StringComparison.Ordinal) &&
            !path.AsSpan(2).Contains(':') && string.Equals(path, System.IO.Path.GetFullPath(path), StringComparison.Ordinal) &&
            new DriveInfo(path[..3]).DriveType == DriveType.Fixed;
        if (!path.EndsWith(".msi", StringComparison.OrdinalIgnoreCase) ||
            (!fixedDrive && !WindowsProtectedBrokerLease.IsCanonicalVolumePath(path)))
            throw new InvalidDataException("Expected a canonical staged MSI path on a local drive.");
    }

    private static bool IsProductVersion(string value)
    {
        if (value.Length is < 5 or > 13) return false;
        var fields = value.Split('.');
        return fields.Length == 3 && WithinRange(fields[0], byte.MaxValue) && WithinRange(fields[1], byte.MaxValue) &&
            WithinRange(fields[2], ushort.MaxValue);

        static bool WithinRange(string field, ushort max) => field is { Length: > 0 } &&
            (field.Length == 1 || field[0] != '0') && field.All(char.IsAsciiDigit) &&
            ushort.TryParse(field, out var number) && number <= max;
    }

    private static void VerifyDatabase(string path, Guid family, string platform, string version)
    {
        // A null persistence argument means MSIDBOPEN_READONLY. There is no session or installation invocation.
        Check(MsiOpenDatabase(path, 0, out var database));
        try
        {
            var upgradeCode = ReadProperty(database, "SELECT `Value` FROM `Property` WHERE `Property` = 'UpgradeCode'");
            if (!Guid.TryParseExact(upgradeCode, "B", out var actualFamily) || actualFamily != family)
                throw new InvalidDataException("The staged MSI has a different UpgradeCode.");
            var allUsers = ReadProperty(database, "SELECT `Value` FROM `Property` WHERE `Property` = 'ALLUSERS'");
            var perUser = ReadProperty(database, "SELECT `Value` FROM `Property` WHERE `Property` = 'MSIINSTALLPERUSER'");
            if (allUsers != "1" || perUser is not null)
                throw new InvalidDataException("The staged MSI must declare fixed machine installation scope.");
            if (ReadProperty(database, "SELECT `Value` FROM `Property` WHERE `Property` = 'ProductVersion'") != version)
                throw new InvalidDataException("The staged MSI ProductVersion differs from the signed release version.");
            VerifySummary(database, platform);
            RequireEmbeddedPayload(database);
        }
        finally { MsiCloseHandle(database); }
    }

    private static unsafe void VerifySummary(uint database, string platform) // sonda-ignore: cs/unsafe-code -- MSI writes synchronously to a pinned, bounded metadata buffer.
    {
        Check(MsiGetSummaryInformation(database, null, 0, out var summary));
        try
        {
            Span<char> buffer = stackalloc char[MaximumMetadataCharacters + 1];
            uint size = (uint)buffer.Length;
            fixed (char* output = buffer)
                Check(MsiSummaryInfoGetProperty(summary, TemplateSummary, out var type, out _, out _, output, ref size), VariantString, type);
            var template = buffer[..(int)size];
            if (!template.StartsWith(platform, StringComparison.Ordinal) || template.Length <= platform.Length ||
                template[platform.Length] != ';')
                throw new InvalidDataException("The staged MSI Template Summary differs from the machine architecture.");

            size = (uint)buffer.Length;
            int wordCount;
            fixed (char* output = buffer)
                Check(MsiSummaryInfoGetProperty(summary, WordCountSummary, out var type, out wordCount, out _, output, ref size), VariantInt32, type);
            if (wordCount < 0 || (wordCount & SummaryCompressed) == 0 ||
                (wordCount & (SummaryAdministrativeImage | SummaryDoesNotRequireElevation)) != 0)
                throw new InvalidDataException("The staged MSI Summary Information must describe an original compressed machine package.");
        }
        finally { MsiCloseHandle(summary); }
    }

    private static void RequireEmbeddedPayload(uint database)
    {
        var cabinets = new HashSet<string>(StringComparer.Ordinal);
        var lastSequence = 0;
        ReadRows(database, "SELECT `Cabinet`, `Source`, `LastSequence` FROM `Media` ORDER BY `DiskId`", MaximumMediaRows, row =>
        {
            var cabinet = ReadString(row, 1);
            var sequence = MsiRecordGetInteger(row, 3);
            if (cabinet is not { Length: > 1 and <= 63 } || cabinet[0] != '#' || ReadString(row, 2).Length != 0 ||
                sequence <= lastSequence)
                throw new InvalidDataException("The staged MSI refers to external source media.");
            cabinets.Add(cabinet[1..]);
            lastSequence = sequence;
        });
        if (cabinets.Count == 0) throw new InvalidDataException("The staged MSI must have embedded source media.");
        ReadRows(database, "SELECT `Name`, `Data` FROM `_Streams`", MaximumPackageRows, row =>
        {
            if (cabinets.Remove(ReadString(row, 1))) RequireStandaloneCabinet(row);
        });
        if (cabinets.Count != 0) throw new InvalidDataException("The staged MSI is missing an embedded cabinet.");

        if (ReadRows(database, "SELECT `Attributes`, `Sequence` FROM `File`", MaximumPackageRows, row =>
            {
                var attributes = MsiRecordGetInteger(row, 1);
                var sequence = MsiRecordGetInteger(row, 2);
                if (sequence <= 0 || sequence > lastSequence ||
                    (attributes != NullInteger && (attributes < 0 || (attributes & FileNoncompressed) != 0)))
                    throw new InvalidDataException("The staged MSI has files outside its compressed source media.");
            }) == 0)
            throw new InvalidDataException("The staged MSI has no files.");
    }

    private static unsafe void RequireStandaloneCabinet(uint row) // sonda-ignore: cs/unsafe-code -- MSI reads the CAB header into a fixed, bounded buffer.
    {
        // Check the fixed MS-CAB header. A previous/next cabinet may pull bytes from outside the signed MSI.
        var streamSize = MsiRecordDataSize(row, 2);
        Span<byte> header = stackalloc byte[CabinetHeaderLength];
        uint count = (uint)header.Length;
        fixed (byte* bytes = header)
            Check(MsiRecordReadStream(row, 2, bytes, ref count));
        var declaredSize = BinaryPrimitives.ReadUInt32LittleEndian(header[8..]);
        if (count != CabinetHeaderLength || !header.StartsWith("MSCF"u8) ||
            declaredSize < CabinetHeaderLength || declaredSize > streamSize ||
            (BinaryPrimitives.ReadUInt16LittleEndian(header[30..]) & CabinetContinuationFlags) != 0)
            throw new InvalidDataException("The staged MSI does not contain a complete standalone cabinet.");
    }

    private static string? ReadProperty(uint database, string query)
    {
        string? value = null;
        ReadRows(database, query, 1, row => value = ReadString(row, 1));
        return value;
    }

    private static int ReadRows(uint database, string query, int limit, Action<uint> read)
    {
        Check(MsiDatabaseOpenView(database, query, out var view));
        try
        {
            Check(MsiViewExecute(view, 0));
            for (var count = 0; ; count++)
            {
                var status = MsiViewFetch(view, out var record);
                if (status == NoMoreItems) return count;
                Check(status);
                try
                {
                    if (count == limit) throw new InvalidDataException("Unexpected number of MSI metadata entries.");
                    read(record);
                }
                finally { MsiCloseHandle(record); }
            }
        }
        finally { MsiCloseHandle(view); }
    }

    private static unsafe string ReadString(uint record, uint field) // sonda-ignore: cs/unsafe-code -- The native record call receives a pinned buffer and its capacity.
    {
        Span<char> buffer = stackalloc char[MaximumMetadataCharacters + 1];
        uint size = (uint)buffer.Length;
        fixed (char* output = buffer)
            Check(MsiRecordGetString(record, field, output, ref size));
        return new string(buffer[..(int)size]);
    }

    private static void Check(uint status)
    {
        if (status != 0) throw new InvalidDataException($"Could not read the staged MSI metadata (Windows Installer status {status}).");
    }

    private static void Check(uint status, uint expectedType, uint actualType)
    {
        Check(status);
        if (actualType != expectedType) throw new InvalidDataException("The staged MSI summary property has the wrong type.");
    }

    public void Dispose() => lease.Dispose();

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [LibraryImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetFileInformationByHandleEx(SafeFileHandle file, int informationClass,
        out NativeFileIdInfo information, uint size);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [LibraryImport("msi.dll", EntryPoint = "MsiOpenDatabaseW", StringMarshalling = StringMarshalling.Utf16)]
    private static partial uint MsiOpenDatabase(string path, nint mode, out uint database);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [LibraryImport("msi.dll", EntryPoint = "MsiDatabaseOpenViewW", StringMarshalling = StringMarshalling.Utf16)]
    private static partial uint MsiDatabaseOpenView(uint database, string query, out uint view);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [LibraryImport("msi.dll")]
    private static partial uint MsiViewExecute(uint view, uint parameters);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [LibraryImport("msi.dll")]
    private static partial uint MsiViewFetch(uint view, out uint record);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [LibraryImport("msi.dll", EntryPoint = "MsiRecordGetStringW")]
    private static unsafe partial uint MsiRecordGetString(uint record, uint field, char* value, ref uint length); // sonda-ignore: cs/unsafe-code -- Pointer and capacity are required by the MSI ABI.

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [LibraryImport("msi.dll")]
    private static partial int MsiRecordGetInteger(uint record, uint field);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [LibraryImport("msi.dll")]
    private static partial uint MsiRecordDataSize(uint record, uint field);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [LibraryImport("msi.dll")]
    private static unsafe partial uint MsiRecordReadStream(uint record, uint field, byte* buffer, ref uint length); // sonda-ignore: cs/unsafe-code -- Pointer and byte capacity are required by the MSI ABI.

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [LibraryImport("msi.dll", EntryPoint = "MsiGetSummaryInformationW", StringMarshalling = StringMarshalling.Utf16)]
    private static partial uint MsiGetSummaryInformation(uint database, string? path, uint count, out uint summary);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [LibraryImport("msi.dll", EntryPoint = "MsiSummaryInfoGetPropertyW")]
    private static unsafe partial uint MsiSummaryInfoGetProperty(uint summary, uint property, out uint type, // sonda-ignore: cs/unsafe-code -- Pointer and capacity are required by the MSI ABI.
        out int number, out ulong fileTime, char* value, ref uint length);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [LibraryImport("msi.dll")]
    private static partial uint MsiCloseHandle(uint handle);
}
