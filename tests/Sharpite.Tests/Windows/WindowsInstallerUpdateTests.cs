using System.Runtime.InteropServices;
using System.Reflection.PortableExecutable;
using Xunit;

namespace Sharpite.Tests;

/// <summary>Checks that signed Windows updater artifacts are handed to the correct setup engine.</summary>
public sealed class WindowsInstallerUpdateTests
{
    /// <summary>A setup EXE cannot be passed to Windows Installer as an MSI package.</summary>
    [Fact]
    public void MsiRequiresACompoundDocument()
    {
        using var file = new TemporaryPackage();
        File.WriteAllBytes(file.Path, "MZnot-a-package"u8.ToArray());
        Assert.Throws<InvalidDataException>(() => WindowsInstallerUpdate.VerifyFormat(file.Path, WindowsInstallerKind.Msi));
        File.WriteAllBytes(file.Path, [0xd0, 0xcf, 0x11, 0xe0, 0xa1, 0xb1, 0x1a, 0xe1]);
        WindowsInstallerUpdate.VerifyFormat(file.Path, WindowsInstallerKind.Msi);
    }

    /// <summary>A published DLL cannot be launched as a setup executable.</summary>
    [Fact]
    public void WindowsExecutableMustBeAnExecutableImage()
    {
        using var file = new TemporaryPackage();
        File.Copy(typeof(WindowsInstallerUpdate).Assembly.Location, file.Path, overwrite: true);
        Assert.Throws<InvalidDataException>(() => WindowsInstallerUpdate.VerifyFormat(file.Path, WindowsInstallerKind.Exe));
        if (OperatingSystem.IsWindows() && Environment.ProcessPath is { } executable)
            WindowsInstallerUpdate.VerifyFormat(executable, WindowsInstallerKind.Exe);
    }

    /// <summary>A portable update must use the installed app's machine type.</summary>
    [Fact]
    public void PortableExecutableMustMatchTheRunningArchitecture()
    {
        if (!OperatingSystem.IsWindows() || Environment.ProcessPath is not { } executable ||
            RuntimeInformation.ProcessArchitecture is not (Architecture.X86 or Architecture.X64 or Architecture.Arm64)) return;
        using var file = new TemporaryPackage();
        File.Copy(executable, file.Path, overwrite: true);
        WindowsInstallerUpdate.VerifyFormat(file.Path, WindowsInstallerKind.Portable);
        using (var stream = File.Open(file.Path, FileMode.Open, FileAccess.ReadWrite))
        {
            using var reader = new BinaryReader(stream, System.Text.Encoding.UTF8, leaveOpen: true);
            using var writer = new BinaryWriter(stream, System.Text.Encoding.UTF8, leaveOpen: true);
            stream.Position = 0x3c;
            var peOffset = reader.ReadInt32();
            stream.Position = peOffset + sizeof(uint);
            writer.Write(RuntimeInformation.ProcessArchitecture == Architecture.Arm64 ? (ushort)0x8664 : (ushort)0xaa64);
        }
        Assert.Throws<InvalidDataException>(() => WindowsInstallerUpdate.VerifyFormat(file.Path, WindowsInstallerKind.Portable));
    }

    /// <summary>Installer target names and portable images retain the process architecture.</summary>
    [Theory]
    [InlineData(Architecture.X86, Machine.I386, "win-x86")]
    [InlineData(Architecture.X64, Machine.Amd64, "win-x64")]
    [InlineData(Architecture.Arm64, Machine.Arm64, "win-arm64")]
    public void UpdateTargetUsesProcessArchitecture(Architecture architecture, Machine machine, string prefix)
    {
        Assert.Equal(machine, WindowsInstallerUpdate.PortableMachine(architecture));
        Assert.Equal($"{prefix}-msi", WindowsInstallerUpdate.Target(WindowsInstallerKind.Msi, architecture));
        Assert.Equal($"{prefix}-exe", WindowsInstallerUpdate.Target(WindowsInstallerKind.Exe, architecture));
        Assert.Equal($"{prefix}-portable", WindowsInstallerUpdate.Target(WindowsInstallerKind.Portable, architecture));
        Assert.Null(WindowsInstallerUpdate.Target(WindowsInstallerKind.Exe, Architecture.Arm));
        Assert.Equal(Machine.Unknown, WindowsInstallerUpdate.PortableMachine(Architecture.Arm));
    }

    private sealed class TemporaryPackage : IDisposable
    {
        internal string Path { get; } = System.IO.Path.GetTempFileName();

        public void Dispose() => File.Delete(Path);
    }
}
