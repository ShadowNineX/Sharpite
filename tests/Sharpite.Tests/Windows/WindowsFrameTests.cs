using System.Runtime.ExceptionServices;
using System.Runtime.Versioning;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.Graphics.Dwm;
using Windows.Win32.UI.Accessibility;
using Windows.Win32.UI.WindowsAndMessaging;
using Xunit;

namespace Sharpite.Tests;

/// <summary>Prevents the process-wide desktop host from overlapping other tests.</summary>
[CollectionDefinition("Windows desktop host", DisableParallelization = true)]
public sealed class WindowsDesktopHostCollection;

/// <summary>Checks native title bar themes on temporary Windows frames.</summary>
[Collection("Windows desktop host")]
public sealed class WindowsFrameTests
{
    /// <summary>System and fixed themes respond independently to settings messages.</summary>
    [Fact]
    public void TitleBarThemesFollowSystemOrPinnedMode()
    {
        if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 14393)) return;
        ExceptionDispatchInfo? failure = null;
        var thread = new Thread(() =>
        {
            if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 14393)) return;
            try { CheckFrames(); }
            catch (Exception ex) { failure = ExceptionDispatchInfo.Capture(ex); }
        }) { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        Assert.True(thread.Join(TimeSpan.FromSeconds(10)), "The frame test timed out.");
        failure?.Throw();
    }

    [SupportedOSPlatform("windows10.0.14393")]
    private static unsafe void CheckFrames()
    {
        Assert.Equal(1, WindowsHost.Initialize(true));
        try
        {
            var icon = Path.Combine(AppContext.BaseDirectory, "Sharpite.Tests.exe");
            WindowsIcons.Load(icon);
            Assert.NotEqual(0, WindowsIcons.Small);
            Assert.Equal(0, WindowsIcons.UseFile("relative.ico"));
            Assert.Equal(0, WindowsIcons.UseFile(Path.Combine(AppContext.BaseDirectory, "missing.ico")));
            Assert.Equal(1, WindowsHost.Create(1, "Sharpite frame test", 400, 200, "about:blank", "", 0, 0, "", TitleBarTheme.System));
            Assert.Equal(1, WindowsHost.Create(2, "Sharpite frame test dark", 400, 200, "about:blank", "", 0, 0, "", TitleBarTheme.Dark));
            var first = WindowsHost.Find(1);
            var second = WindowsHost.Find(2);
            Assert.NotNull(first);
            Assert.NotNull(second);
            Assert.False(first.ApplyTheme((TitleBarTheme)3));

            int tray = WindowsHost.SetTray("Frame recovery", "", "Open\nQuit");
            if (tray == 1)
            {
                uint restart = PInvoke.RegisterWindowMessage("TaskbarCreated");
                Assert.NotEqual(0u, restart);
                PInvoke.SendMessage((HWND)WindowsHost.Dispatcher, restart, default, default);
                Assert.Equal(1, WindowsHost.SetTray("Updated", "", "Quit"));
            }
            else
            {
                Assert.Equal(0, tray);
                Assert.True(PInvoke.FindWindow("Shell_TrayWnd", null).IsNull,
                    "Tray registration failed despite an available taskbar.");
                Console.WriteLine("No shell taskbar: verified tray fallback, continuing native frame checks.");
            }
            Assert.Equal(1, WindowsHost.SetMenu(1, "First"));
            Assert.Equal(1, WindowsHost.SetMenu(1, "Second"));
            Assert.True(first.Control(WindowControl.Resizable, 0, 0));
            Assert.False(first.Resizable);
            Assert.True(first.Control(WindowControl.Fullscreen, 1, 0));
            Assert.True(first.Fullscreen);
            Assert.True(first.Control(WindowControl.Fullscreen, 0, 0));
            Assert.False(first.Fullscreen);
            Assert.False(first.Resizable);
            var attribute = (DWMWINDOWATTRIBUTE)20;
            int actual = 0;
            if (PInvoke.DwmGetWindowAttribute(first.Handle, attribute, &actual, sizeof(int)).Failed)
                Assert.Skip("DWM does not expose immersive dark mode.");
            HIGHCONTRASTW contrast = new() { cbSize = (uint)sizeof(HIGHCONTRASTW) };
            bool highContrast = PInvoke.SystemParametersInfo((SYSTEM_PARAMETERS_INFO_ACTION)0x42,
                (uint)sizeof(HIGHCONTRASTW), &contrast, 0) && ((uint)contrast.dwFlags & 1) != 0;
            int dark = highContrast ? 0 : 1;
            int expected = WindowsFrame.ReadTheme() == 1 ? dark : 0;
            Assert.Equal(expected, actual);
            Check(second.Handle, dark);
            Assert.True(second.ApplyTheme(TitleBarTheme.Light));
            Check(second.Handle, 0);
            Assert.True(first.ApplyTheme(TitleBarTheme.Dark));
            Check(first.Handle, dark);
            Check(second.Handle, 0);
            Assert.True(first.ApplyTheme(TitleBarTheme.System));
            Check(first.Handle, expected);

            int opposite = 1 - expected, one = 1;
            Assert.True(PInvoke.DwmSetWindowAttribute(first.Handle, attribute, &opposite, sizeof(int)).Succeeded);
            Assert.True(PInvoke.DwmSetWindowAttribute(second.Handle, attribute, &one, sizeof(int)).Succeeded);
            PInvoke.SendMessage(first.Handle, 0x001A, default, default);
            PInvoke.SendMessage(second.Handle, 0x031A, default, default);
            Check(first.Handle, expected);
            Check(second.Handle, 0);
        }
        finally { WindowsHost.Quit(); WindowsHost.Run(); }
    }

    [SupportedOSPlatform("windows10.0.14393")]
    private static unsafe void Check(HWND window, int expected)
    {
        int actual = 0;
        Assert.True(PInvoke.DwmGetWindowAttribute(window, (DWMWINDOWATTRIBUTE)20, &actual, sizeof(int)).Succeeded);
        Assert.Equal(expected, actual);
    }
}
