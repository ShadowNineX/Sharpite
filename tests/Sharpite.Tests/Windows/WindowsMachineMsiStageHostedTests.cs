using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text.Json;
using Microsoft.Win32.SafeHandles;
using Xunit;

namespace Sharpite.Tests;

/// <summary>Qualifies protected MSI staging under the real elevated and filtered hosted runner tokens.</summary>
[SupportedOSPlatform("windows")]
public sealed partial class WindowsMachineMsiStageHostedTests
{
    private const int TokenElevationType = 18;
    private const int TokenLinkedToken = 19;
    private const int TokenElevation = 20;
    private const int FullToken = 2;
    private const int LimitedToken = 3;
    private const int AccessDenied = unchecked((int)0x80070005);
    private const string StagePrefix = "Sharpite.Update.";
    private const string ScratchPrefix = "sharpite-machine-msi-stage-";
    private const string AppId = "org.sharpite.msi-probe";
    private const string Family = "6d33f5c2-78bc-4876-a22c-9e2f1978df25";

    /// <summary>Proves the protected directory, linked-token isolation and cleanup without opening an installer session.</summary>
    [Fact(Explicit = true)]
    public async Task HostedMachineStageIsPrivateAndCleansUpEveryAttempt()
    {
        if (!OperatingSystem.IsWindowsVersionAtLeast(10) || !IsHostedRun())
            Assert.Skip("Only the dedicated disposable GitHub-hosted Windows stage qualification can run this test.");

        var architecture = Environment.GetEnvironmentVariable("SHARPITE_MACHINE_STAGE_TEST_ARCH");
        var (process, host, platform) = architecture switch
        {
            "x86" => (Architecture.X86, Architecture.X64, "Intel"),
            "x64" => (Architecture.X64, Architecture.X64, "x64"),
            "arm64" => (Architecture.Arm64, Architecture.Arm64, "Arm64"),
            _ => throw new InvalidOperationException("The hosted stage probe requires an explicit architecture.")
        };
        Assert.Equal(process, RuntimeInformation.ProcessArchitecture);
        Assert.Equal(host, RuntimeInformation.OSArchitecture);
        using var elevated = WindowsIdentity.GetCurrent();
        Assert.False(elevated.IsSystem);
        Assert.True(new WindowsPrincipal(elevated).IsInRole(WindowsBuiltInRole.Administrator));
        Assert.Equal(1, ReadTokenInt(elevated.AccessToken, TokenElevation));
        Assert.Equal(FullToken, ReadTokenInt(elevated.AccessToken, TokenElevationType));
        using var filteredToken = ReadLinkedToken(elevated.AccessToken);
        WindowsIdentity.RunImpersonated(filteredToken, () =>
        {
            using var filtered = WindowsIdentity.GetCurrent();
            Assert.Equal(elevated.User, filtered.User);
            Assert.False(new WindowsPrincipal(filtered).IsInRole(WindowsBuiltInRole.Administrator));
        });
        Assert.Equal(0, ReadTokenInt(filteredToken, TokenElevation));
        Assert.Equal(LimitedToken, ReadTokenInt(filteredToken, TokenElevationType));

        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using var fixture = new WindowsMachineMsiUpdateTests.Fixture();
        fixture.Create(template: platform + ";1033");
        var registration = new WindowsMachinePolicyRegistration(1, AppId, architecture!, "perMachine", "Probe.exe", "msi",
            Family, "1.0.0", key.ExportSubjectPublicKeyInfo());
        var policy = WindowsMachineUpdatePolicy.ParseRegistration(JsonSerializer.SerializeToUtf8Bytes(registration,
            WindowsMachinePolicyJson.Default.WindowsMachinePolicyRegistration), @"C:\Program Files\" + AppId, process);
        var envelope = fixture.Sign(policy, key);
        var token = TestContext.Current.CancellationToken;
        var baselines = SnapshotStages();
        async Task AttemptStage(Stream source, byte[] signed, CancellationToken cancellationToken)
        {
            // If a regression unexpectedly accepts an invalid package, dispose it before the assertion fails.
            using var unexpected = await WindowsMachineMsiStage.CreateAsync(policy, signed, source, cancellationToken);
        }

        using (var source = File.OpenRead(fixture.Path))
        using (var stage = await WindowsMachineMsiStage.CreateAsync(policy, envelope, source, token))
        {
            var package = stage.VerifiedPath;
            var directory = Path.GetDirectoryName(package)!;
            Assert.True(IsStageName(Path.GetFileName(directory), StagePrefix));
            Assert.Equal("package.msi", Path.GetFileName(package));
            Assert.True(WindowsProtectedBrokerLease.IsCanonicalVolumePath(package));
            Assert.DoesNotContain(directory, baselines, StringComparer.OrdinalIgnoreCase);
            using (var file = File.OpenRead(package))
                WindowsMachineMsiStage.RequirePrivateDescriptor(WindowsProtectedBrokerLease.ReadDescriptor(file.SafeFileHandle), directory: false);

            var sentinel = Path.Combine(directory, "filtered-token-sentinel.fixture");
            try
            {
                WindowsIdentity.RunImpersonated(filteredToken, () =>
                {
                    using var effective = WindowsIdentity.GetCurrent(ifImpersonating: true);
                    Assert.NotNull(effective);
                    Assert.Equal(elevated.User, effective.User);
                    Assert.Equal(0, ReadTokenInt(effective.AccessToken, TokenElevation));
                    using (var control = File.OpenRead(fixture.Path)) Assert.True(control.Length > 0);
                    var read = Assert.Throws<UnauthorizedAccessException>(() => File.OpenRead(package).Dispose());
                    Assert.Equal(AccessDenied, read.HResult);
                    var create = Assert.Throws<UnauthorizedAccessException>(() => File.Open(sentinel, FileMode.CreateNew, FileAccess.Write).Dispose());
                    Assert.Equal(AccessDenied, create.HResult);
                });
            }
            finally { if (File.Exists(sentinel)) File.Delete(sentinel); }

            stage.Dispose();
            stage.Dispose();
            Assert.Throws<ObjectDisposedException>(() => stage.VerifiedPath);
            Assert.False(Directory.Exists(directory));
        }
        RequireBaseline(baselines);

        var bytes = await File.ReadAllBytesAsync(fixture.Path, token);
        using (var shortSource = new MemoryStream(bytes, 0, bytes.Length - 1, writable: false))
            await Assert.ThrowsAsync<InvalidDataException>(() => AttemptStage(shortSource, envelope, token));
        RequireBaseline(baselines);
        using (var longSource = new MemoryStream([.. bytes, 0], writable: false))
            await Assert.ThrowsAsync<InvalidDataException>(() => AttemptStage(longSource, envelope, token));
        RequireBaseline(baselines);
        var metadataEnvelope = fixture.Sign(policy, key, version: "2.0.0");
        using (var wrongVersion = new MemoryStream(bytes, writable: false))
            await Assert.ThrowsAsync<InvalidDataException>(() => AttemptStage(wrongVersion, metadataEnvelope, token));
        RequireBaseline(baselines);
        bytes[0] ^= 0xff;
        using (var badDigest = new MemoryStream(bytes, writable: false))
            await Assert.ThrowsAsync<InvalidDataException>(() => AttemptStage(badDigest, envelope, token));
        RequireBaseline(baselines);

        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(token);
        using (var cancelSource = new CancelOnRead(bytes, cancellation))
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => AttemptStage(cancelSource, envelope, cancellation.Token));
        RequireBaseline(baselines);
    }

    private static bool IsHostedRun()
    {
        if (Environment.GetEnvironmentVariable("GITHUB_ACTIONS") != "true" ||
            Environment.GetEnvironmentVariable("SHARPITE_CI_RUNNER") != "github-hosted" ||
            Environment.GetEnvironmentVariable("RUNNER_ENVIRONMENT") != "github-hosted" ||
            Environment.GetEnvironmentVariable("RUNNER_OS") != "Windows" ||
            Environment.GetEnvironmentVariable("GITHUB_REPOSITORY") != "ShadowNineX/Sharpite" ||
            Environment.GetEnvironmentVariable("GITHUB_EVENT_NAME") is not ("push" or "workflow_dispatch"))
            return false;
        var runnerTemp = Environment.GetEnvironmentVariable("RUNNER_TEMP");
        var scope = Environment.GetEnvironmentVariable("SHARPITE_MACHINE_STAGE_TEST_TEMP");
        if (runnerTemp is null || scope is null || !Path.IsPathFullyQualified(runnerTemp) || !Path.IsPathFullyQualified(scope) ||
            !IsStageName(Path.GetFileName(scope), ScratchPrefix) || !Directory.Exists(scope))
            return false;
        return string.Equals(Path.GetDirectoryName(Path.GetFullPath(scope)), Path.TrimEndingDirectorySeparator(Path.GetFullPath(runnerTemp)),
                StringComparison.OrdinalIgnoreCase) &&
            string.Equals(Path.TrimEndingDirectorySeparator(Path.GetTempPath()), scope, StringComparison.OrdinalIgnoreCase) &&
            (File.GetAttributes(scope) & FileAttributes.ReparsePoint) == 0;
    }

    private static bool IsStageName(string name, string prefix) => name.StartsWith(prefix, StringComparison.Ordinal) &&
        Guid.TryParseExact(name.AsSpan(prefix.Length), "N", out _);

    private static HashSet<string> SnapshotStages()
    {
        using var root = WindowsProtectedBrokerLease.OpenApprovedProgramFiles();
        return Directory.EnumerateDirectories(root.ResolvedPath, StagePrefix + "*")
            .Where(directory => IsStageName(Path.GetFileName(directory), StagePrefix))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
    }

    private static void RequireBaseline(HashSet<string> baseline) => Assert.Empty(SnapshotStages().Except(baseline, StringComparer.OrdinalIgnoreCase));

    private static int ReadTokenInt(SafeAccessTokenHandle token, int field)
    {
        Assert.True(GetTokenInt(token, field, out var value, sizeof(int), out var length),
            $"GetTokenInformation({field}) failed with {Marshal.GetLastPInvokeError()}.");
        Assert.Equal(sizeof(int), length);
        return value;
    }

    private static SafeAccessTokenHandle ReadLinkedToken(SafeAccessTokenHandle token)
    {
        var read = GetTokenPointer(token, TokenLinkedToken, out var linked, IntPtr.Size, out var length);
        var error = Marshal.GetLastPInvokeError();
        var handle = new SafeAccessTokenHandle(linked);
        if (read && length == IntPtr.Size && !handle.IsInvalid) return handle;
        handle.Dispose();
        throw new InvalidOperationException($"The hosted identity does not expose a usable linked token ({error}).");
    }

    private sealed class CancelOnRead(byte[] bytes, CancellationTokenSource cancellation) : MemoryStream(bytes, writable: false)
    {
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            cancellation.Cancel();
            return base.ReadAsync(buffer, cancellationToken);
        }
    }

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [LibraryImport("advapi32.dll", EntryPoint = "GetTokenInformation", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetTokenInt(SafeAccessTokenHandle token, int field, out int value, int capacity, out int length);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [LibraryImport("advapi32.dll", EntryPoint = "GetTokenInformation", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetTokenPointer(SafeAccessTokenHandle token, int field, out nint value, int capacity, out int length);
}
