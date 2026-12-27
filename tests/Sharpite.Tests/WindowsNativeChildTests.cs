using Xunit;
using System.Runtime.InteropServices;

namespace Sharpite.Tests;

/// <summary>Checks trusted native child configuration.</summary>
public sealed partial class WindowsNativeChildTests
{
    /// <summary>Rejects invalid bounds and conflicting owners.</summary>
    [Fact]
    public void ChildValidatesBoundsAndCannotHaveAnOwner()
    {
        var options = new WindowOptions("child");
        Assert.Throws<ArgumentOutOfRangeException>(() => options.EmbedInNativeWindow(0, 0, 0, 1, 1));
        Assert.Throws<ArgumentOutOfRangeException>(() => options.EmbedInNativeWindow(123, 0, 0, 0, 1));
        Assert.Same(options, options.EmbedInNativeWindow(123, -3, 5, 40, 50));
        Assert.Throws<InvalidOperationException>(() => options.OwnedBy("main"));
        Assert.Throws<InvalidOperationException>(() => options.OwnedByNativeWindow(123));
        Assert.Throws<InvalidOperationException>(() => new WindowOptions("child").OwnedBy("main").EmbedInNativeWindow(123, 0, 0, 1, 1));
        Assert.Throws<InvalidOperationException>(() => new WindowOptions("child").OwnedByNativeWindow(123).EmbedInNativeWindow(123, 0, 0, 1, 1));
    }

    /// <summary>Requires the Windows system backend.</summary>
    [Fact]
    public void ChildRequiresWindowsSystemWebview()
    {
        using var app = SharpiteApp.CreateBuilder().UseBackend(WebViewBackend.Chromium).Build();
        var window = new Window(app, 1, new WindowOptions("child").EmbedInNativeWindow(123, 0, 0, 1, 1), null, null);
        Assert.Throws<PlatformNotSupportedException>(() => window.CreateShell());
    }

    /// <summary>Rejects an invalid parent before native creation.</summary>
    [Fact]
    public void InvalidParentFailsBeforeCreation()
    {
        if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 14393)) return;
        using var app = SharpiteApp.CreateBuilder().Build();
        var window = new Window(app, 1, new WindowOptions("child").EmbedInNativeWindow(-1, 0, 0, 1, 1), null, null);
        Assert.Throws<ArgumentException>(() => window.CreateShell());
    }

    /// <summary>Excludes message-only windows while accepting a hidden desktop parent.</summary>
    [Fact]
    public void ParentValidationDistinguishesMessageOnlyAndHiddenWindows()
    {
        if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 14393)) return;
        nint hidden = CreateWindowEx(0, "STATIC", "", 0, 0, 0, 5, 5, 0, 0, 0, 0);
        nint message = CreateWindowEx(0, "STATIC", "", 0, 0, 0, 0, 0, -3, 0, 0, 0);
        nint nested = message == 0 ? 0 : CreateWindowEx(0, "STATIC", "", 0x40000000, 0, 0, 1, 1, message, 0, 0, 0);
        try
        {
            Assert.NotEqual(0, hidden);
            Assert.NotEqual(0, message);
            Assert.NotEqual(0, nested);
            Assert.True(WindowsNativeChild.IsValid(hidden));
            Assert.True(WindowsNativeOwner.IsValid(hidden));
            Assert.False(WindowsNativeChild.IsValid(message));
            Assert.False(WindowsNativeChild.IsValid(nested));
            Assert.False(WindowsNativeOwner.IsValid(message));
        }
        finally
        {
            if (nested != 0) DestroyWindow(nested);
            if (message != 0) DestroyWindow(message);
            if (hidden != 0) DestroyWindow(hidden);
        }
    }

    [LibraryImport("user32.dll", EntryPoint = "CreateWindowExW", StringMarshalling = StringMarshalling.Utf16)]
    private static partial nint CreateWindowEx(uint exStyle, string className, string title, uint style, int x, int y,
        int width, int height, nint parent, nint menu, nint instance, nint parameter);
    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool DestroyWindow(nint window);
}
