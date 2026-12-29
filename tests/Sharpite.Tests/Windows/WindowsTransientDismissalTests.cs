using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.UI.WindowsAndMessaging;
using Xunit;

namespace Sharpite.Tests;

/// <summary>Checks Windows focus relationships using private hidden windows.</summary>
public sealed class WindowsTransientDismissalTests
{
    /// <summary>Keeps child and owned popup focus within the transient frame's family.</summary>
    [Fact]
    public void FocusFamilyIncludesChildrenAndOwnedPopupsWithoutIncludingSiblings()
    {
        if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 14393)) return;
        var windows = new List<HWND>();
        try
        {
            var parent = Create(0);
            var frame = Create(WINDOW_STYLE.WS_POPUP, parent);
            var child = Create(WINDOW_STYLE.WS_CHILD, frame);
            var popup = Create(WINDOW_STYLE.WS_POPUP, frame);
            var nestedPopup = Create(WINDOW_STYLE.WS_POPUP, popup);
            var popupChild = Create(WINDOW_STYLE.WS_CHILD, nestedPopup);
            var sibling = Create(WINDOW_STYLE.WS_POPUP, parent);

            Assert.True(WindowsTransientDismissal.InFamily(frame, frame));
            Assert.True(WindowsTransientDismissal.InFamily(frame, child));
            Assert.True(WindowsTransientDismissal.InFamily(frame, popup));
            Assert.True(WindowsTransientDismissal.InFamily(frame, nestedPopup));
            Assert.True(WindowsTransientDismissal.InFamily(frame, popupChild));
            Assert.False(WindowsTransientDismissal.InFamily(frame, parent));
            Assert.False(WindowsTransientDismissal.InFamily(frame, sibling));
            Assert.False(WindowsTransientDismissal.InFamily(frame, default));
        }
        finally
        {
            for (int i = windows.Count - 1; i >= 0; i--) PInvoke.DestroyWindow(windows[i]);
        }

        unsafe HWND Create(WINDOW_STYLE style, HWND owner = default) // sonda-ignore: cs/unsafe-code -- The fixture supplies no CREATESTRUCT parameter.
        {
            var window = PInvoke.CreateWindowEx(0, "STATIC", "", style, 0, 0, 10, 10, owner, null, null, null);
            Assert.False(window.IsNull);
            windows.Add(window);
            return window;
        }
    }
}
