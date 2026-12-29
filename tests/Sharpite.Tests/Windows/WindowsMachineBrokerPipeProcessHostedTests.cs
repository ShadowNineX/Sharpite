using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Microsoft.Win32.SafeHandles;
using Xunit;

namespace Sharpite.Tests;

/// <summary>Qualifies a same-integrity broker rendezvous across two owned test processes.</summary>
[SupportedOSPlatform("windows")]
public sealed class WindowsMachineBrokerPipeProcessHostedTests
{
    /// <summary>The snapshot borrows a current-process pseudo handle and leaves its ownership with the caller.</summary>
    [Fact]
    public void RetainedSnapshotBorrowsCurrentProcessPseudoHandle()
    {
        if (!OperatingSystem.IsWindowsVersionAtLeast(10)) return;
        using var current = new SafeProcessHandle((nint)(-1), ownsHandle: false);
        var snapshot = WindowsMachineBrokerPeerIdentity.ReadRetainedProcess(current);
        Assert.True(snapshot.ProcessId == Environment.ProcessId && snapshot.CreatedFileTime > 0);
        Assert.False(current.IsClosed);
    }

    /// <summary>A handle requesting only query-limited-information and synchronize can read the snapshot.</summary>
    [Fact]
    public void RetainedSnapshotAcceptsExplicitMinimalProcessRights()
    {
        if (!OperatingSystem.IsWindowsVersionAtLeast(10)) return;
        using var handle = WindowsMachineBrokerPipeProcessFixture.OpenCurrentForSnapshot();
        var snapshot = WindowsMachineBrokerPeerIdentity.ReadRetainedProcess(handle);
        Assert.True(snapshot.ProcessId == Environment.ProcessId && WindowsMachineBrokerPeerIdentity.IsRetainedProcessAlive(handle));
        Assert.False(handle.IsClosed);
    }

    /// <summary>Process image buffer growth is bounded and limited to insufficient-buffer errors.</summary>
    /// <param name="current">The allocation which was passed to Win32.</param>
    /// <param name="error">The status returned by the image query.</param>
    /// <param name="next">The next allocation, or zero when no retry is appropriate.</param>
    [Theory]
    [InlineData(512, 122, 1024)]
    [InlineData(16384, 122, 32768)]
    [InlineData(32767, 122, 32768)]
    [InlineData(32768, 122, 0)]
    [InlineData(512, 5, 0)]
    [InlineData(512, 6, 0)]
    [InlineData(512, 87, 0)]
    public void ProcessImagePathRetryUsesOnlyTheBoundedInsufficientBufferCase(int current, int error, int next)
    {
        if (!OperatingSystem.IsWindowsVersionAtLeast(10)) return;
        Assert.Equal(next, WindowsMachineBrokerPeerIdentity.NextProcessImageCapacity(current, error));
    }

    /// <summary>The physical volume path reader can resolve an inert file beyond its initial native buffer.</summary>
    [Fact]
    public void PhysicalImagePathCanExceedTheInitialBuffer()
    {
        if (!OperatingSystem.IsWindowsVersionAtLeast(10)) return;
        var fixture = Directory.CreateTempSubdirectory("sharpite-long-image-path-");
        try
        {
            var path = fixture.FullName;
            for (var index = 0; index < 5; index++) path = Path.Combine(path, new string((char)('a' + index), 110));
            Directory.CreateDirectory(path);
            var image = Path.Combine(path, "inert.fixture");
            File.WriteAllText(image, "inert");
            using var handle = File.OpenHandle(image);
            var resolved = WindowsProtectedBrokerLease.ReadFinalPath(handle);
            Assert.True(resolved.Length > 512);
            Assert.True(WindowsProtectedBrokerLease.IsCanonicalVolumePath(resolved));
            Assert.Equal("inert.fixture", Path.GetFileName(resolved));
        }
        finally { fixture.Delete(recursive: true); }
    }

    /// <summary>Both peers retain and compare kernel process, image and primary-token identity without sending bytes.</summary>
    [Fact(Explicit = true)]
    public async Task HostedSeparateProcessesBindBothEndpoints()
    {
        WindowsMachineBrokerPipeProcessFixture.RequireHosted();
        var executable = Environment.ProcessPath;
        Assert.True(string.Equals(Path.GetFileName(executable), "Sharpite.Tests.exe", StringComparison.OrdinalIgnoreCase),
            "The fixture requires its published self-contained test apphost.");
        using var image = File.OpenHandle(executable!, FileMode.Open, FileAccess.Read, FileShare.Read);
        var physicalImage = WindowsProtectedBrokerLease.ReadFinalPath(image);
        var imageIdentity = WindowsMachineMsiUpdate.FileIdentity.Read(image);
        var parent = WindowsMachineBrokerPeerIdentity.ReadCurrentProcess();
        WindowsMachineBrokerPipeProcessFixture.RequireImage(parent, physicalImage, imageIdentity);

        var operation = Guid.NewGuid();
        var directory = Path.Combine(Environment.GetEnvironmentVariable("RUNNER_TEMP")!, WindowsMachineBrokerPipeProcessFixture.Prefix + operation.ToString("N"));
        Directory.CreateDirectory(directory);
        using var timeout = WindowsMachineBrokerPipeProcessFixture.Deadline();
        var token = timeout.Token;
        bool fixtureFailed = false;
        try
        {
            var start = new ProcessStartInfo(executable!)
            {
                WorkingDirectory = directory,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true
            };
            foreach (var argument in new[] { "-class", "Sharpite.Tests.WindowsMachineBrokerPipeProcessHostedChildTests", "-explicit", "only", "-failSkips" })
                start.ArgumentList.Add(argument);
            start.Environment.Clear();
            foreach (var name in new[] { "SystemRoot", "WINDIR", "RUNNER_TEMP", "RUNNER_OS", "RUNNER_ENVIRONMENT", "SHARPITE_CI_RUNNER",
                "GITHUB_ACTIONS", "GITHUB_REPOSITORY", "GITHUB_EVENT_NAME" })
                start.Environment[name] = Environment.GetEnvironmentVariable(name);
            start.Environment["TEMP"] = directory;
            start.Environment["TMP"] = directory;
            start.Environment[WindowsMachineBrokerPipeProcessFixture.DirectoryVariable] = directory;
            start.Environment[WindowsMachineBrokerPipeProcessFixture.ParentPidVariable] = parent.ProcessId.ToString(CultureInfo.InvariantCulture);
            start.Environment[WindowsMachineBrokerPipeProcessFixture.ParentCreationVariable] = parent.CreatedFileTime.ToString(CultureInfo.InvariantCulture);
            using var child = Process.Start(start) ?? throw new InvalidOperationException("Could not start the inert pipe fixture child.");
            Task? discardOutput = null;
            Task? discardErrors = null;
            bool childFailed = false;
            try
            {
                discardOutput = child.StandardOutput.BaseStream.CopyToAsync(Stream.Null, token);
                discardErrors = child.StandardError.BaseStream.CopyToAsync(Stream.Null, token);
                var childHandle = child.SafeHandle;
                var expected = WindowsMachineBrokerPeerIdentity.ReadRetainedProcess(childHandle);
                WindowsMachineBrokerPipeProcessFixture.RequireImage(expected, physicalImage, imageIdentity);
                WindowsMachineBrokerPipeProcessFixture.RequireSameLogon(parent, expected);

                using var server = WindowsMachineBrokerPipe.CreateServer(operation, expected);
                WindowsMachineBrokerPipeProcessFixture.Mark(directory, WindowsMachineBrokerPipeProcessFixture.ServerReady);
                var reported = await server.WaitForPeerAsync(token);
                await WindowsMachineBrokerPipeProcessFixture.WaitForMarker(directory, WindowsMachineBrokerPipeProcessFixture.ChildChecked, childHandle, token);
                WindowsMachineBrokerPeerIdentity.RequireEndpoint(expected, WindowsMachineBrokerPeerIdentity.ReadRetainedProcess(childHandle),
                    reported.ProcessId, reported.SessionId);
                WindowsMachineBrokerPipeProcessFixture.Mark(directory, WindowsMachineBrokerPipeProcessFixture.ParentChecked);
                await child.WaitForExitAsync(token);
                Assert.Equal(0, child.ExitCode);
            }
            catch
            {
                childFailed = true;
                throw;
            }
            finally
            {
                try { await ReapChildAsync(child, discardOutput, discardErrors); }
                catch when (childFailed)
                {
                    // Report the earlier fixture failure even if its child cleanup also fails.
                }
            }
        }
        catch
        {
            fixtureFailed = true;
            throw;
        }
        finally
        {
            try
            {
                if ((File.GetAttributes(directory) & FileAttributes.ReparsePoint) != 0)
                    throw new IOException("The hosted fixture marker directory was replaced.");
                foreach (var marker in WindowsMachineBrokerPipeProcessFixture.Markers) File.Delete(Path.Combine(directory, marker));
                Directory.Delete(directory);
            }
            catch (Exception cleanup) when (fixtureFailed && cleanup is IOException or UnauthorizedAccessException)
            {
                // Leave unexpected contents in the disposable fixture directory and report the earlier failure.
            }
        }
    }

    private static async Task ReapChildAsync(Process child, Task? output, Task? errors)
    {
        bool reapFailed = false;
        try
        {
            if (!child.HasExited)
            {
                try { child.Kill(); }
                catch (InvalidOperationException) when (child.HasExited) { }
                Assert.True(child.WaitForExit(5000), "The owned inert fixture child did not exit.");
            }
        }
        catch
        {
            reapFailed = true;
            throw;
        }
        finally
        {
            try { await ObserveDrainsAsync(output, errors); }
            catch when (reapFailed)
            {
                // Keep the reaping failure if a drain also fails.
            }
        }
    }

    private static async Task ObserveDrainsAsync(Task? output, Task? errors)
    {
        var drains = Task.WhenAll(output ?? Task.CompletedTask, errors ?? Task.CompletedTask);
        try { await drains.WaitAsync(TimeSpan.FromSeconds(5)); }
        catch (TimeoutException)
        {
            // A delayed drain is still observed when disposing the child process closes its streams.
            _ = drains.ContinueWith(static failed => _ = failed.Exception, CancellationToken.None,
                TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            throw;
        }
    }
}

/// <summary>Child endpoint of the hosted no-byte pipe fixture.</summary>
[SupportedOSPlatform("windows")]
public sealed class WindowsMachineBrokerPipeProcessHostedChildTests
{
    /// <summary>Checks the fixture parent's retained process before and after the kernel reports the pipe server.</summary>
    [Fact(Explicit = true)]
    public async Task HostedChildChecksItsFixtureParent()
    {
        WindowsMachineBrokerPipeProcessFixture.RequireHosted();
        var directory = Environment.GetEnvironmentVariable(WindowsMachineBrokerPipeProcessFixture.DirectoryVariable);
        if (directory is null) Assert.Skip("Only the dedicated two-process fixture can start this child endpoint.");
        var operation = WindowsMachineBrokerPipeProcessFixture.RequireDirectory(directory);
        var parentPid = int.Parse(Environment.GetEnvironmentVariable(WindowsMachineBrokerPipeProcessFixture.ParentPidVariable)!, CultureInfo.InvariantCulture);
        var parentCreation = long.Parse(Environment.GetEnvironmentVariable(WindowsMachineBrokerPipeProcessFixture.ParentCreationVariable)!, CultureInfo.InvariantCulture);
        using var parentHandle = WindowsMachineBrokerPipeProcessFixture.OpenActualParent(parentPid);
        var expected = WindowsMachineBrokerPeerIdentity.ReadRetainedProcess(parentHandle);
        var child = WindowsMachineBrokerPeerIdentity.ReadCurrentProcess();
        Assert.True(expected.ProcessId == parentPid && expected.CreatedFileTime == parentCreation,
            "The launched child could not bind the retained fixture parent.");
        WindowsMachineBrokerPipeProcessFixture.RequireImage(expected, child.ImagePath, child.ImageFile);
        WindowsMachineBrokerPipeProcessFixture.RequireSameLogon(child, expected);
        using var timeout = WindowsMachineBrokerPipeProcessFixture.Deadline();
        var token = timeout.Token;
        await WindowsMachineBrokerPipeProcessFixture.WaitForMarker(directory, WindowsMachineBrokerPipeProcessFixture.ServerReady, parentHandle, token);
        using var client = WindowsMachineBrokerPipe.Connect(operation, expected);
        WindowsMachineBrokerPeerIdentity.RequireEndpoint(expected, WindowsMachineBrokerPeerIdentity.ReadRetainedProcess(parentHandle),
            client.Server.ProcessId, client.Server.SessionId);
        WindowsMachineBrokerPipeProcessFixture.Mark(directory, WindowsMachineBrokerPipeProcessFixture.ChildChecked);
        await WindowsMachineBrokerPipeProcessFixture.WaitForMarker(directory, WindowsMachineBrokerPipeProcessFixture.ParentChecked, parentHandle, token);
    }
}

[SupportedOSPlatform("windows")]
internal static partial class WindowsMachineBrokerPipeProcessFixture
{
    internal const string Prefix = "sharpite-pipe-process-";
    internal const string DirectoryVariable = "SHARPITE_BROKER_PIPE_PROCESS_DIR";
    internal const string ParentPidVariable = "SHARPITE_BROKER_PIPE_PARENT_PID";
    internal const string ParentCreationVariable = "SHARPITE_BROKER_PIPE_PARENT_CREATION";
    internal const string ServerReady = "listener-ready";
    internal const string ChildChecked = "child-checked";
    internal const string ParentChecked = "parent-checked";
    internal static IReadOnlyList<string> Markers { get; } = [ServerReady, ChildChecked, ParentChecked];

    internal static void RequireHosted()
    {
        var root = Environment.GetEnvironmentVariable("RUNNER_TEMP");
        if (!OperatingSystem.IsWindowsVersionAtLeast(10) || Environment.GetEnvironmentVariable("GITHUB_ACTIONS") != "true" ||
            Environment.GetEnvironmentVariable("RUNNER_ENVIRONMENT") != "github-hosted" ||
            Environment.GetEnvironmentVariable("SHARPITE_CI_RUNNER") != "github-hosted" ||
            Environment.GetEnvironmentVariable("RUNNER_OS") != "Windows" ||
            Environment.GetEnvironmentVariable("GITHUB_REPOSITORY") != "ShadowNineX/Sharpite" ||
            Environment.GetEnvironmentVariable("GITHUB_EVENT_NAME") is not ("push" or "workflow_dispatch") ||
            root is null || !Path.IsPathFullyQualified(root) || !Directory.Exists(root) ||
            (File.GetAttributes(root) & FileAttributes.ReparsePoint) != 0)
            Assert.Skip("The two-process pipe fixture requires a disposable GitHub-hosted Windows runner.");
    }

    internal static Guid RequireDirectory(string directory)
    {
        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(Environment.GetEnvironmentVariable("RUNNER_TEMP")!));
        var name = Path.GetFileName(directory);
        Assert.True(Path.IsPathFullyQualified(directory) && string.Equals(Path.GetDirectoryName(directory), root,
            StringComparison.OrdinalIgnoreCase) && name.StartsWith(Prefix, StringComparison.Ordinal) &&
            (File.GetAttributes(directory) & FileAttributes.ReparsePoint) == 0,
            "The child requires its exact disposable runner directory.");
        return Guid.ParseExact(name.AsSpan(Prefix.Length), "N");
    }

    internal static void RequireImage(WindowsMachineBrokerPeerIdentity peer, string expectedPath, WindowsMachineMsiUpdate.FileIdentity expectedId) =>
        Assert.True(string.Equals(peer.ImagePath, expectedPath, StringComparison.OrdinalIgnoreCase) && peer.ImageFile == expectedId,
            "The process image does not match the retained fixture image.");

    internal static void RequireSameLogon(WindowsMachineBrokerPeerIdentity first, WindowsMachineBrokerPeerIdentity second)
    {
        var left = first.Token;
        var right = second.Token;
        Assert.True(first.ProcessId != second.ProcessId && left.Type == WindowsMachineTokenType.Primary &&
            right.Type == WindowsMachineTokenType.Primary && !left.IsAppContainer && !right.IsAppContainer && !left.UiAccess && !right.UiAccess &&
            left.SessionId != 0 && left.SessionId == right.SessionId && left.LogonSid is not null && Equals(left.LogonSid, right.LogonSid) &&
            left.User.Equals(right.User) && left.AuthenticationId == right.AuthenticationId &&
            left.Integrity == right.Integrity && left.Elevation == right.Elevation && left.IsElevated == right.IsElevated,
            "The endpoints must run in two processes with the same primary logon and integrity.");
    }

    internal static SafeProcessHandle OpenActualParent(int parentPid)
    {
        using var current = Process.GetCurrentProcess();
        const int processBasicInformation = 0;
        var size = (uint)Marshal.SizeOf<BasicProcessInformation>();
        Assert.True(parentPid > 0 && NtQueryInformationProcess(current.SafeHandle, processBasicInformation, out var information, size,
                out var returned) == 0 && returned == size && information.ParentProcessId == (nuint)parentPid,
            "The child can inspect only its actual fixture parent.");
        return OpenForSnapshot(parentPid);
    }

    internal static SafeProcessHandle OpenCurrentForSnapshot() => OpenForSnapshot(Environment.ProcessId);

    private static SafeProcessHandle OpenForSnapshot(int processId)
    {
        const uint queryLimitedInformation = 0x1000;
        const uint synchronize = 0x100000;
        var process = OpenProcess(queryLimitedInformation | synchronize, 0, (uint)processId);
        if (!process.IsInvalid) return process;
        process.Dispose();
        throw new InvalidOperationException("Could not acquire query and wait access to the expected fixture process.");
    }

    // Marker files coordinate timing only. No process or pipe identity is inferred from them.
    internal static void Mark(string directory, string name) => File.Open(Path.Combine(directory, name), FileMode.CreateNew).Dispose();

    internal static async Task WaitForMarker(string directory, string name, SafeProcessHandle peer, CancellationToken token)
    {
        var marker = Path.Combine(directory, name);
        while (!File.Exists(marker))
        {
            if (!WindowsMachineBrokerPeerIdentity.IsRetainedProcessAlive(peer))
                throw new InvalidOperationException("The inert fixture peer exited before reaching its rendezvous marker.");
            await Task.Delay(TimeSpan.FromMilliseconds(20), token);
        }
        token.ThrowIfCancellationRequested();
    }

    internal static CancellationTokenSource Deadline()
    {
        var token = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        token.CancelAfter(TimeSpan.FromSeconds(20));
        return token;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BasicProcessInformation
    {
        internal int ExitStatus;
        internal nint Peb;
        internal nuint AffinityMask;
        internal int BasePriority;
        internal nuint ProcessId;
        internal nuint ParentProcessId;
    }

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [LibraryImport("ntdll.dll")]
    private static partial int NtQueryInformationProcess(SafeProcessHandle process, int informationClass, out BasicProcessInformation data,
        uint capacity, out uint size);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [LibraryImport("kernel32.dll")]
    private static partial SafeProcessHandle OpenProcess(uint access, int inherit, uint processId);
}
