using System.Runtime.InteropServices;
using System.Text.Json;
using Windows.Win32.Foundation;
using Windows.Win32.UI.WindowsAndMessaging;
using Xunit;

namespace Sharpite.Tests;

/// <summary>Verifies Windows attention requests before submission to the shell.</summary>
public sealed class WindowsTaskbarAttentionTests
{
    /// <summary>Only the documented attention levels and null reach the native operation.</summary>
    [Fact]
    public void FrontendAttentionLevelsAreStrictlyValidated()
    {
        Assert.Null(Window.ParseAttention(JsonSerializer.SerializeToElement<string?>(null)));
        Assert.Equal(WindowAttention.Critical, Window.ParseAttention(JsonSerializer.SerializeToElement("critical")));
        Assert.Equal(WindowAttention.Informational, Window.ParseAttention(JsonSerializer.SerializeToElement("informational")));
        Assert.Throws<ArgumentException>(() => Window.ParseAttention(JsonSerializer.SerializeToElement("Critical")));
        Assert.Throws<ArgumentException>(() => Window.ParseAttention(JsonSerializer.SerializeToElement(1)));
    }

    /// <summary>Checks the signals and cadence for each native attention request.</summary>
    [Theory]
    [InlineData(null, (uint)FLASHWINFO_FLAGS.FLASHW_STOP, 0u)]
    [InlineData(WindowAttention.Critical, (uint)(FLASHWINFO_FLAGS.FLASHW_ALL | FLASHWINFO_FLAGS.FLASHW_TIMERNOFG), uint.MaxValue)]
    [InlineData(WindowAttention.Informational, (uint)FLASHWINFO_FLAGS.FLASHW_TRAY, 4u)]
    public void SelectsNativeAttentionSignal(WindowAttention? attention, uint flags, uint count)
    {
        if (!OperatingSystem.IsWindowsVersionAtLeast(6, 1)) return;
        var target = (HWND)(nint)1;
        var flash = WindowsTaskbar.CreateAttentionFlash(target, attention, focused: false);
        Assert.True(flash.HasValue);
        var request = flash.GetValueOrDefault();
        Assert.Equal(target, request.hwnd);
        Assert.Equal((uint)Marshal.SizeOf<FLASHWINFO>(), request.cbSize);
        Assert.Equal(flags, (uint)request.dwFlags);
        Assert.Equal(count, request.uCount);
        Assert.Equal(0u, request.dwTimeout);
    }

    /// <summary>Skips new flashes for a focused window and still allows cancellation.</summary>
    [Fact]
    public void FocusedWindowCanStopAnExistingFlash()
    {
        if (!OperatingSystem.IsWindowsVersionAtLeast(6, 1)) return;
        var target = (HWND)(nint)1;
        Assert.Null(WindowsTaskbar.CreateAttentionFlash(target, WindowAttention.Critical, focused: true));
        Assert.Null(WindowsTaskbar.CreateAttentionFlash(target, WindowAttention.Informational, focused: true));
        Assert.Equal(FLASHWINFO_FLAGS.FLASHW_STOP,
            WindowsTaskbar.CreateAttentionFlash(target, null, focused: true)?.dwFlags);
        Assert.False(WindowsTaskbar.RequestUserAttention(0, null));
    }

    /// <summary>Rejects an undefined attention level before dispatching to the UI.</summary>
    [Fact]
    public void ManagedRequestRejectsUnknownAttentionLevel()
    {
        using var app = SharpiteApp.CreateBuilder().Build();
        var window = new Window(app, 1, new WindowOptions("test"), null, null);
        Assert.Throws<ArgumentOutOfRangeException>("attention", () => { _ = window.RequestUserAttentionAsync((WindowAttention)3); });
    }
}
