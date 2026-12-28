using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Windows.Win32.Foundation;
using Xunit;

namespace Sharpite.Tests;

/// <summary>Checks raw HWND validation with disposable same-process windows.</summary>
[Collection("Windows desktop host")]
public sealed partial class WindowsNativeOwnerValidationTests
{
    /// <summary>Only a live top-level HWND from the current thread is accepted.</summary>
    [Fact]
    public void ValidatesNativeOwnerThreadAndWindowKind()
    {
        if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 14393)) return;
        using var created = new ManualResetEventSlim();
        using var inspected = new ManualResetEventSlim();
        var cancellationToken = TestContext.Current.CancellationToken;
        ExceptionDispatchInfo? failure = null;
        nint owner = 0;
        var thread = new Thread(() =>
        {
            try
            {
                if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 14393)) return;
                owner = CreateWindowEx(0, "STATIC", "", 0x00CF0000, 0, 0, 100, 100, 0, 0, 0, 0);
                Assert.NotEqual(0, owner);
                try
                {
                    var child = CreateWindowEx(0, "STATIC", "", 0x40000000, 0, 0, 10, 10, owner, 0, 0, 0);
                    Assert.NotEqual(0, child);
                    Assert.True(WindowsNativeOwner.IsValid(owner));
                    Assert.False(WindowsNativeOwner.IsValid(child));
                    Assert.False(WindowsNativeOwner.IsValid(0));
                    created.Set();
                    Assert.True(inspected.Wait(TimeSpan.FromSeconds(10), cancellationToken));
                }
                finally { DestroyWindow(owner); }
                Assert.False(WindowsNativeOwner.IsValid(owner));
            }
            catch (Exception ex) { failure = ExceptionDispatchInfo.Capture(ex); created.Set(); }
        }) { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        Assert.True(created.Wait(TimeSpan.FromSeconds(10), cancellationToken));
        try
        {
            failure?.Throw();
            Assert.False(WindowsNativeOwner.IsValid(owner));
        }
        finally { inspected.Set(); }
        Assert.True(thread.Join(TimeSpan.FromSeconds(10)));
        failure?.Throw();
    }

    /// <summary>Cooperative validation observes a top-level owner on a different thread.</summary>
    [Fact]
    public void CapturesCooperativeOwnerIdentityAndNativeRelation()
    {
        if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 14393)) return;
        using var inspected = new ManualResetEventSlim();
        using var created = new ManualResetEventSlim();
        var cancellationToken = TestContext.Current.CancellationToken;
        ExceptionDispatchInfo? failure = null;
        nint owner = 0, child = 0, owned = 0;
        var thread = new Thread(() =>
        {
            try
            {
                if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 14393)) return;
                owner = CreateWindowEx(0, "STATIC", "", 0x00CF0000, 0, 0, 100, 100, 0, 0, 0, 0);
                Assert.NotEqual(0, owner);
                try
                {
                    child = CreateWindowEx(0, "STATIC", "", 0x40000000, 0, 0, 10, 10, owner, 0, 0, 0);
                    owned = CreateWindowEx(0, "STATIC", "", 0x80000000, 0, 0, 10, 10, owner, 0, 0, 0);
                    Assert.NotEqual(0, child);
                    Assert.NotEqual(0, owned);
                    created.Set();
                    Assert.True(inspected.Wait(TimeSpan.FromSeconds(10), cancellationToken));
                }
                finally { DestroyWindow(owner); }
            }
            catch (Exception ex) { failure = ExceptionDispatchInfo.Capture(ex); created.Set(); }
        }) { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        Assert.True(created.Wait(TimeSpan.FromSeconds(10), cancellationToken));
        WindowsCooperativeOwner captured;
        try
        {
            failure?.Throw();
            Assert.False(WindowsNativeOwner.IsValid(owner));
            Assert.True(WindowsCooperativeOwner.TryCapture(owner, Environment.ProcessId, out captured));
            Assert.Equal(owner, captured.Handle);
            Assert.NotEqual(0u, captured.ThreadId);
            Assert.True(captured.IsCurrent());
            Assert.True(captured.Matches((HWND)owned));
            Assert.False(captured.Matches((HWND)child));
            Assert.False(WindowsCooperativeOwner.TryCapture(child, Environment.ProcessId, out _));
            Assert.False(WindowsCooperativeOwner.TryCapture(owner, 0, out _));
            Assert.False(WindowsCooperativeOwner.TryCapture(owner, Environment.ProcessId ^ 1, out _));
        }
        finally { inspected.Set(); }
        Assert.True(thread.Join(TimeSpan.FromSeconds(10)));
        failure?.Throw();
        Assert.False(captured.IsCurrent());
        Assert.False(captured.Matches((HWND)owned));
    }

    [SupportedOSPlatform("windows")]
    [LibraryImport("user32.dll", EntryPoint = "CreateWindowExW", StringMarshalling = StringMarshalling.Utf16)]
    private static partial nint CreateWindowEx(uint exStyle, string className, string title, uint style, int x, int y,
        int width, int height, nint parent, nint menu, nint instance, nint parameter);

    [SupportedOSPlatform("windows")]
    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool DestroyWindow(nint window);
}
