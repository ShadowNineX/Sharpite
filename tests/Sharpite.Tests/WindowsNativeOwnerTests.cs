using Xunit;

namespace Sharpite.Tests;

/// <summary>Checks trusted native owner configuration.</summary>
public sealed class WindowsNativeOwnerTests
{
    /// <summary>Rejects missing handles and ambiguous combinations in either order.</summary>
    [Fact]
    public void NativeAndManagedOwnersAreExclusive()
    {
        var options = new WindowOptions("child");
        Assert.Throws<ArgumentOutOfRangeException>(() => options.OwnedByNativeWindow(0));
        Assert.Same(options, options.OwnedByNativeWindow(123));
        Assert.Throws<InvalidOperationException>(() => options.OwnedBy("main"));
        var managed = new WindowOptions("child").OwnedBy("main");
        Assert.Throws<InvalidOperationException>(() => managed.OwnedByNativeWindow(123));
    }

    /// <summary>Rejects the native owner on Chromium before creating a window.</summary>
    [Fact]
    public void NativeOwnerRequiresWindowsSystemWebview()
    {
        using var app = SharpiteApp.CreateBuilder().UseBackend(WebViewBackend.Chromium).Build();
        var window = new Window(app, 1, new WindowOptions("child").OwnedByNativeWindow(123), null, null);
        Assert.Throws<PlatformNotSupportedException>(() => window.CreateShell());
    }

    /// <summary>A stale or invalid HWND is rejected before native window creation.</summary>
    [Fact]
    public void InvalidNativeOwnerFailsBeforeCreation()
    {
        if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 14393)) return;
        using var app = SharpiteApp.CreateBuilder().Build();
        var window = new Window(app, 1, new WindowOptions("child").OwnedByNativeWindow(-1), null, null);
        Assert.Throws<ArgumentException>(() => window.CreateShell());
    }
}
