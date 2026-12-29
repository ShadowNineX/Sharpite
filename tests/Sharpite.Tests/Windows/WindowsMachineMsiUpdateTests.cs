using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text.Json;
using Xunit;

namespace Sharpite.Tests;

/// <summary>Exercises the read-only MSI validation contract with inert installer databases.</summary>
[SupportedOSPlatform("windows")]
public sealed class WindowsMachineMsiUpdateTests
{
    private const string AppId = "org.sharpite.msi-probe";
    private const string Family = "6d33f5c2-78bc-4876-a22c-9e2f1978df25";
    private const string ReleaseVersion = "255.255.65535";

    /// <summary>A matching machine database is accepted and retains its write and deletion guard until disposal.</summary>
    /// <param name="architecture">The installed application architecture.</param>
    /// <param name="name">The architecture used by the signed feed.</param>
    /// <param name="platform">The native MSI Template Summary platform.</param>
    [Theory]
    [InlineData(Architecture.X86, "x86", "Intel")]
    [InlineData(Architecture.X64, "x64", "x64")]
    [InlineData(Architecture.Arm64, "arm64", "Arm64")]
    public void HoldsMatchingPackageReadLease(Architecture architecture, string name, string platform)
    {
        if (!OperatingSystem.IsWindows()) return;
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using var fixture = new Fixture();
        fixture.Create(template: platform + ";1033");
        var policy = Policy(key, architecture, name);
        var signed = fixture.Sign(policy, key);

        using (var verified = WindowsMachineMsiUpdate.OpenVerified(policy, fixture.Path, signed))
        {
            Assert.Equal(fixture.Path, verified.Path);
            Assert.Throws<IOException>(() => File.Open(fixture.Path, FileMode.Open, FileAccess.Write).Dispose());
            Assert.Throws<IOException>(() => File.Move(fixture.Path, fixture.Path + ".moved"));
        }
        File.Move(fixture.Path, fixture.Path + ".moved");
    }

    /// <summary>A trusted signature cannot make mismatched MSI declarations pass machine policy.</summary>
    /// <param name="family">The declared MSI UpgradeCode.</param>
    /// <param name="allUsers">The ALLUSERS value if present.</param>
    /// <param name="perUser">The MSIINSTALLPERUSER value if present.</param>
    /// <param name="version">The ProductVersion declaration.</param>
    /// <param name="template">The Template Summary declaration.</param>
    /// <param name="wordCount">The Word Count Summary flags.</param>
    [Theory]
    [InlineData("ae07e4fd-73a8-4599-a39e-279da05654f7", "1", null, ReleaseVersion, "x64;1033", 2)]
    [InlineData(Family, null, null, ReleaseVersion, "x64;1033", 2)]
    [InlineData(Family, "2", null, ReleaseVersion, "x64;1033", 2)]
    [InlineData(Family, "1", "1", ReleaseVersion, "x64;1033", 2)]
    [InlineData(Family, "1", null, "255.255.65534", "x64;1033", 2)]
    [InlineData(Family, "1", null, "255.255.65535.0", "x64;1033", 2)]
    [InlineData(Family, "1", null, ReleaseVersion, "Arm64;1033", 2)]
    [InlineData(Family, "1", null, ReleaseVersion, "x64,Arm64;1033", 2)]
    [InlineData(Family, "1", null, ReleaseVersion, "x64;1033", 10)]
    [InlineData(Family, "1", null, ReleaseVersion, "x64;1033", 6)]
    public void RejectsMismatchedMetadata(string family, string? allUsers, string? perUser, string version,
        string template, int wordCount)
    {
        if (!OperatingSystem.IsWindows()) return;
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using var fixture = new Fixture();
        fixture.Create(family, allUsers, perUser, version, template, wordCount);
        var policy = Policy(key);
        var signed = fixture.Sign(policy, key);
        Assert.Throws<InvalidDataException>(() => WindowsMachineMsiUpdate.OpenVerified(policy, fixture.Path, signed));
    }

    /// <summary>An embedded cabinet cannot direct the installer to a second cabinet.</summary>
    [Fact]
    public void RejectsCabinetContinuation()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using var fixture = new Fixture();
        fixture.Create(cabinetFlags: 2);
        var policy = Policy(key);
        var signed = fixture.Sign(policy, key);
        var error = Assert.Throws<InvalidDataException>(() => WindowsMachineMsiUpdate.OpenVerified(policy, fixture.Path, signed));
        Assert.Contains("standalone cabinet", error.Message, StringComparison.Ordinal);
    }

    /// <summary>Media and file declarations must source payload bytes from the signed database.</summary>
    /// <param name="cabinet">The cabinet name in the Media table.</param>
    /// <param name="source">The optional Media source override.</param>
    /// <param name="embeddedCabinet">Whether the cabinet stream is present.</param>
    /// <param name="attributes">The File attributes.</param>
    /// <param name="wordCount">The package compression defaults.</param>
    [Theory]
    [InlineData("payload.cab", null, true, 0, 2)]
    [InlineData("#payload.cab", "ExternalSource", true, 0, 2)]
    [InlineData("#payload.cab", null, false, 0, 2)]
    [InlineData("#payload.cab", null, true, 8192, 2)]
    [InlineData("#payload.cab", null, true, 0, 0)]
    public void RejectsExternalOrMissingPayloadMedia(string cabinet, string? source, bool embeddedCabinet, int attributes, int wordCount)
    {
        if (!OperatingSystem.IsWindows()) return;
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using var fixture = new Fixture();
        fixture.Create(wordCount: wordCount, cabinet: cabinet, mediaSource: source, embeddedCabinet: embeddedCabinet,
            fileAttributes: attributes);
        var policy = Policy(key);
        var signed = fixture.Sign(policy, key);
        Assert.Throws<InvalidDataException>(() => WindowsMachineMsiUpdate.OpenVerified(policy, fixture.Path, signed));
    }

    /// <summary>Signed release version and digest checks run before MSI metadata acceptance.</summary>
    [Fact]
    public void RejectsTamperedBytesAndNonMsiReleaseVersions()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using var fixture = new Fixture();
        fixture.Create();
        var policy = Policy(key);
        foreach (var version in new[] { "256.0.0", "2.256.0", "2.0.65536", "2.0.0-rc.1", "2.0.0+build" })
        {
            var invalid = fixture.Sign(policy, key, version);
            Assert.Throws<InvalidDataException>(() => WindowsMachineMsiUpdate.OpenVerified(policy, fixture.Path, invalid));
        }
        var signed = fixture.Sign(policy, key);
        using (var file = File.OpenWrite(fixture.Path)) file.WriteByte(0);
        var error = Assert.Throws<InvalidDataException>(() => WindowsMachineMsiUpdate.OpenVerified(policy, fixture.Path, signed));
        Assert.Contains("does not match the signed release", error.Message, StringComparison.Ordinal);
    }

    private static WindowsMachineUpdatePolicy Policy(ECDsa key, Architecture architecture = Architecture.X64, string name = "x64")
    {
        var registration = new WindowsMachinePolicyRegistration(1, AppId, name, "perMachine", "Probe.exe", "msi",
            Family, "1.0.0", key.ExportSubjectPublicKeyInfo());
        return WindowsMachineUpdatePolicy.ParseRegistration(
            JsonSerializer.SerializeToUtf8Bytes(registration, WindowsMachinePolicyJson.Default.WindowsMachinePolicyRegistration),
            @"C:\Program Files\" + AppId, architecture);
    }

    internal sealed class Fixture : IDisposable
    {
        private readonly DirectoryInfo directory = Directory.CreateTempSubdirectory("sharpite-msi-inspection-");
        internal string Path => System.IO.Path.Combine(directory.FullName, "package.msi");

        internal byte[] Sign(WindowsMachineUpdatePolicy policy, ECDsa key, string version = ReleaseVersion)
        {
            using var file = File.OpenRead(Path);
            return new UpdateManifest(1, AppId, policy.Target, version, "https://updates.example/package.msi",
                file.Length, Convert.ToHexString(SHA256.HashData(file))).Sign(key);
        }

        internal void Create(string family = Family, string? allUsers = "1", string? perUser = null,
            string version = ReleaseVersion, string template = "x64;1033", int wordCount = 2,
            string cabinet = "#payload.cab", string? mediaSource = null, bool embeddedCabinet = true, int fileAttributes = 0,
            ushort cabinetFlags = 0)
        {
            Assert.Equal(0u, MsiOpenDatabase(Path, 3, out var database)); // MSIDBOPEN_CREATE, test fixture only.
            try
            {
                Execute(database, "CREATE TABLE `Property` (`Property` CHAR(72) NOT NULL, `Value` CHAR(255) PRIMARY KEY `Property`)");
                SetProperty(database, "UpgradeCode", "{" + family + "}");
                SetProperty(database, "ProductVersion", version);
                if (allUsers is not null) SetProperty(database, "ALLUSERS", allUsers);
                if (perUser is not null) SetProperty(database, "MSIINSTALLPERUSER", perUser);
                Execute(database, "CREATE TABLE `Media` (`DiskId` SHORT NOT NULL, `Cabinet` CHAR(63), `Source` CHAR(72), `LastSequence` SHORT NOT NULL PRIMARY KEY `DiskId`)");
                Execute(database, $"INSERT INTO `Media` (`DiskId`, `Cabinet`, `LastSequence`) VALUES (1, '{cabinet}', 1)");
                if (mediaSource is not null) Execute(database, $"UPDATE `Media` SET `Source` = '{mediaSource}' WHERE `DiskId` = 1");
                Execute(database, "CREATE TABLE `File` (`File` CHAR(72) NOT NULL, `Attributes` SHORT, `Sequence` SHORT NOT NULL PRIMARY KEY `File`)");
                Execute(database, $"INSERT INTO `File` (`File`, `Attributes`, `Sequence`) VALUES ('Payload', {fileAttributes}, 1)");
                if (embeddedCabinet) EmbedInertStream(database, cabinetFlags);
                Assert.Equal(0u, MsiGetSummaryInformation(database, null, 2, out var summary));
                try
                {
                    Assert.Equal(0u, MsiSummaryInfoSetProperty(summary, 7, 30, 0, 0, template));
                    Assert.Equal(0u, MsiSummaryInfoSetProperty(summary, 15, 3, wordCount, 0, null));
                    Assert.Equal(0u, MsiSummaryInfoPersist(summary));
                }
                finally { MsiCloseHandle(summary); }
                Assert.Equal(0u, MsiDatabaseCommit(database));
            }
            finally { MsiCloseHandle(database); }
        }

        private static void SetProperty(uint database, string name, string value) =>
            Execute(database, $"INSERT INTO `Property` (`Property`, `Value`) VALUES ('{name}', '{value}')");

        private void EmbedInertStream(uint database, ushort flags)
        {
            var path = System.IO.Path.Combine(directory.FullName, "payload.fixture");
            var header = new byte[36];
            "MSCF"u8.CopyTo(header);
            BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(8), (uint)header.Length);
            BinaryPrimitives.WriteUInt16LittleEndian(header.AsSpan(30), flags);
            File.WriteAllBytes(path, header);
            var record = MsiCreateRecord(2);
            Assert.NotEqual(0u, record);
            try
            {
                Assert.Equal(0u, MsiRecordSetString(record, 1, "payload.cab"));
                Assert.Equal(0u, MsiRecordSetStream(record, 2, path));
                Assert.Equal(0u, MsiDatabaseOpenView(database, "INSERT INTO `_Streams` (`Name`, `Data`) VALUES (?, ?)", out var view));
                try { Assert.Equal(0u, MsiViewExecute(view, record)); }
                finally { MsiCloseHandle(view); }
            }
            finally { MsiCloseHandle(record); }
        }

        private static void Execute(uint database, string query)
        {
            Assert.Equal(0u, MsiDatabaseOpenView(database, query, out var view));
            try { Assert.Equal(0u, MsiViewExecute(view, 0)); }
            finally { MsiCloseHandle(view); }
        }

        public void Dispose() => directory.Delete(recursive: true);

        [DllImport("msi.dll", EntryPoint = "MsiOpenDatabaseW", CharSet = CharSet.Unicode)]
        private static extern uint MsiOpenDatabase(string path, nint mode, out uint database);

        [DllImport("msi.dll", EntryPoint = "MsiDatabaseOpenViewW", CharSet = CharSet.Unicode)]
        private static extern uint MsiDatabaseOpenView(uint database, string query, out uint view);

        [DllImport("msi.dll")]
        private static extern uint MsiViewExecute(uint view, uint parameters);

        [DllImport("msi.dll")]
        private static extern uint MsiCreateRecord(uint fields);

        [DllImport("msi.dll", EntryPoint = "MsiRecordSetStringW", CharSet = CharSet.Unicode)]
        private static extern uint MsiRecordSetString(uint record, uint field, string value);

        [DllImport("msi.dll", EntryPoint = "MsiRecordSetStreamW", CharSet = CharSet.Unicode)]
        private static extern uint MsiRecordSetStream(uint record, uint field, string path);

        [DllImport("msi.dll", EntryPoint = "MsiGetSummaryInformationW", CharSet = CharSet.Unicode)]
        private static extern uint MsiGetSummaryInformation(uint database, string? path, uint count, out uint summary);

        [DllImport("msi.dll", EntryPoint = "MsiSummaryInfoSetPropertyW", CharSet = CharSet.Unicode)]
        private static extern uint MsiSummaryInfoSetProperty(uint summary, uint property, uint type, int number,
            nint time, string? value);

        [DllImport("msi.dll")]
        private static extern uint MsiSummaryInfoPersist(uint summary);

        [DllImport("msi.dll")]
        private static extern uint MsiDatabaseCommit(uint database);

        [DllImport("msi.dll")]
        private static extern uint MsiCloseHandle(uint handle);
    }
}
