using System.Buffers.Binary;
using System.Net;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using Xunit;

namespace Sharpite.Tests;

/// <summary>Exercises the Linux AppImage swap and recovery transaction on a disposable directory.</summary>
public sealed class AppImageUpdateTests
{
    /// <summary>AppImage updates keep the original pipe protocol unless the UTF-8 socket path is too long.</summary>
    [Fact]
    public void ReadinessUsesShortSocketInADeepOrUnicodeTemporaryDirectory()
    {
        const string id = "17e7f91e83754b26a94d3049b73e2441";
        Assert.Equal(id, UpdateReadiness.AppImageHandoff(id, "/tmp"));
        Assert.Equal("short:" + id, UpdateReadiness.AppImageHandoff(id, "/tmp/" + new string('a', 60)));
        Assert.Equal("short:" + id, UpdateReadiness.AppImageHandoff(id, "/tmp/" + new string('界', 20)));
    }
    /// <summary>An interrupted restart restores the original inode and removes the provisional backup.</summary>
    [Fact]
    public async Task UnconfirmedSwapRestoresOriginalImage()
    {
        if (!OperatingSystem.IsLinux()) return;
        Assert.Equal(256, Marshal.SizeOf<LinuxFileStatus>());
        using var fixture = new Fixture();
        using (var transaction = await fixture.StageAsync())
        {
            transaction.Commit();
            Assert.Equal(fixture.Release, System.IO.File.ReadAllBytes(fixture.Installed));
            Assert.True(LinuxFiles.TryRead(transaction.BackupPath, out var previous));
            Assert.True(previous.SameContents(fixture.Image.File));
            Assert.Equal(Fixture.Mode, System.IO.File.GetUnixFileMode(fixture.Installed));
        }
        Assert.Equal(fixture.Original, System.IO.File.ReadAllBytes(fixture.Installed));
        fixture.Image.RequireUnchanged();
        Assert.Empty(Directory.GetDirectories(fixture.DirectoryPath));
    }

    /// <summary>An independent replacement during staging survives the stale updater.</summary>
    [Fact]
    public async Task StaleUpdaterPreservesExternalReplacement()
    {
        if (!OperatingSystem.IsLinux()) return;
        using var fixture = new Fixture();
        using (var transaction = await fixture.StageAsync())
        {
            var other = Path.Combine(fixture.DirectoryPath, "external.AppImage");
            System.IO.File.WriteAllBytes(other, fixture.Release);
            System.IO.File.Move(other, fixture.Installed, overwrite: true);
            Assert.Throws<IOException>(transaction.Commit);
        }
        Assert.Equal(fixture.Release, System.IO.File.ReadAllBytes(fixture.Installed));
        Assert.Empty(Directory.GetDirectories(fixture.DirectoryPath));
    }

    /// <summary>Only one transaction can hold the installed image lease.</summary>
    [Fact]
    public async Task ConcurrentApplyCannotClaimAnAlreadyLockedImage()
    {
        if (!OperatingSystem.IsLinux()) return;
        using var fixture = new Fixture();
        using (var transaction = await fixture.StageAsync())
        {
            await Assert.ThrowsAsync<IOException>(fixture.StageAsync);
        }
        using (await fixture.StageAsync()) { }
        Assert.Equal(fixture.Original, System.IO.File.ReadAllBytes(fixture.Installed));
        Assert.Empty(Directory.GetDirectories(fixture.DirectoryPath));
    }

    /// <summary>A publisher signature alone cannot turn the wrong artifact format into an installable AppImage.</summary>
    [Fact]
    public async Task SignedWrongArchitectureLeavesTheRunningImageUntouched()
    {
        if (!OperatingSystem.IsLinux()) return;
        using var fixture = new Fixture(wrongArchitecture: true);
        await Assert.ThrowsAsync<InvalidDataException>(fixture.StageAsync);
        Assert.Equal(fixture.Original, System.IO.File.ReadAllBytes(fixture.Installed));
        Assert.Empty(Directory.GetDirectories(fixture.DirectoryPath));
    }

    [SupportedOSPlatform("linux")]
    private sealed class Fixture : IDisposable
    {
        private readonly DirectoryInfo directory = Directory.CreateTempSubdirectory("sharpite-image-test-");
        private readonly HttpClient client;
        internal const UnixFileMode Mode = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
        internal string DirectoryPath => directory.FullName;
        internal string Installed { get; }
        internal byte[] Original { get; } = Package(0x10, false);
        internal byte[] Release { get; }
        internal LinuxAppImage Image { get; }
        private AppUpdate Update { get; }

        internal Fixture(bool wrongArchitecture = false)
        {
            Installed = Path.Combine(DirectoryPath, "App café.AppImage");
            Release = Package(0x11, wrongArchitecture);
            System.IO.File.WriteAllBytes(Installed, Original);
            System.IO.File.SetUnixFileMode(Installed, Mode);
            Image = LinuxAppImage.Capture(Installed, DirectoryPath) ?? throw new InvalidOperationException("The fixture image is not updatable.");
            client = new HttpClient(new ArtifactHandler(Release));
            using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
            var artifact = new Uri("https://feeds.example.invalid/app.AppImage");
            var updater = new AppUpdater("org.example.app", Image.Target, "1.0.0",
                new Uri("https://feeds.example.invalid/latest.json"), key.ExportSubjectPublicKeyInfoPem(), client);
            Update = new AppUpdate(updater, "1.1.0", Release.Length, null, artifact, SHA256.HashData(Release));
        }

        internal Task<AppImageUpdate> StageAsync() =>
            AppImageUpdate.StageAsync(Image, Update, null, TestContext.Current.CancellationToken);

        public void Dispose()
        {
            client.Dispose();
            directory.Delete(recursive: true);
        }

        private static byte[] Package(byte marker, bool wrongArchitecture)
        {
            var bytes = new byte[128];
            "\u007fELF\u0002\u0001\u0001\0AI\u0002"u8.CopyTo(bytes);
            BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(16), 3);
            var x64 = RuntimeInformation.ProcessArchitecture == Architecture.X64;
            BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(18), (ushort)(x64 != wrongArchitecture ? 62 : 183));
            bytes[^1] = marker;
            return bytes;
        }
    }

    private sealed class ArtifactHandler(byte[] release) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(release) });
    }
}
