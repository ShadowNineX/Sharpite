using System.Runtime.Versioning;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.UI.Shell;
using Windows.Win32.UI.WindowsAndMessaging;

namespace Sharpite;

[SupportedOSPlatform("windows10.0")]
internal sealed unsafe class WindowsTray(nint owner, nint defaultIcon) : IDisposable // sonda-ignore: cs/unsafe-code -- Win32 icon and timer APIs use native pointers.
{
    private const uint CallbackMessage = 0x8002;
    private const uint PointerSelect = 0x0400, KeyboardSelect = 0x0401; // NIN_SELECT and NIN_KEYSELECT in shellapi.h.
    private const nuint TimerId = 42;
    private const NOTIFY_ICON_DATA_FLAGS BaseFlags = NOTIFY_ICON_DATA_FLAGS.NIF_MESSAGE | NOTIFY_ICON_DATA_FLAGS.NIF_ICON |
        NOTIFY_ICON_DATA_FLAGS.NIF_TIP | NOTIFY_ICON_DATA_FLAGS.NIF_SHOWTIP;
    private NOTIFYICONDATAW data;
    private bool registered, temporary, ownsIcon, disposed;
    private bool versionFour;

    internal bool Set(string tip, string iconPath)
    {
        if (disposed || owner == 0) return false;
        bool newOwned = !string.IsNullOrEmpty(iconPath);
        HICON icon;
        if (newOwned)
        {
            fixed (char* path = iconPath)
                icon = (HICON)(nint)PInvoke.LoadImage(default(HINSTANCE), new PCWSTR(path), GDI_IMAGE_TYPE.IMAGE_ICON,
                    0, 0, IMAGE_FLAGS.LR_LOADFROMFILE | IMAGE_FLAGS.LR_DEFAULTSIZE);
        }
        else icon = (HICON)defaultIcon;
        if ((nint)icon == 0) return false;
        NOTIFYICONDATAW candidate = NewData(icon);
        CopyText(tip, candidate.szTip.AsSpan());
        var operation = registered ? NOTIFY_ICON_MESSAGE.NIM_MODIFY : NOTIFY_ICON_MESSAGE.NIM_ADD;
        if (!PInvoke.Shell_NotifyIcon(operation, &candidate))
        {
            if (newOwned) PInvoke.DestroyIcon(icon);
            return false;
        }
        if (temporary) PInvoke.KillTimer((HWND)owner, TimerId);
        if (ownsIcon) PInvoke.DestroyIcon(data.hIcon);
        data = candidate;
        registered = true;
        temporary = false;
        ownsIcon = newOwned;
        SetCallbackVersion();
        return true;
    }

    internal bool? Restore()
    {
        if (disposed || !registered) return null;
        // Explorer lost the notification-only icon. Recreate it for the next balloon.
        if (temporary) { Remove(); return null; }
        data.uFlags = BaseFlags;
        if (PInvoke.Shell_NotifyIcon(NOTIFY_ICON_MESSAGE.NIM_MODIFY, in data) ||
            PInvoke.Shell_NotifyIcon(NOTIFY_ICON_MESSAGE.NIM_ADD, in data))
        {
            SetCallbackVersion();
            return true;
        }
        Remove();
        return false;
    }

    internal bool SetTooltip(string tooltip)
    {
        if (disposed || !registered || temporary) return false;
        var update = TooltipUpdate(data, tooltip);
        if (!PInvoke.Shell_NotifyIcon(NOTIFY_ICON_MESSAGE.NIM_MODIFY, in update)) return false;
        update.szTip.AsSpan().CopyTo(data.szTip.AsSpan());
        return true;
    }

    internal static NOTIFYICONDATAW TooltipUpdate(NOTIFYICONDATAW current, string tooltip)
    {
        current.uFlags = NOTIFY_ICON_DATA_FLAGS.NIF_TIP | NOTIFY_ICON_DATA_FLAGS.NIF_SHOWTIP;
        CopyText(tooltip, current.szTip.AsSpan());
        return current;
    }

    internal void Expire()
    {
        if (temporary) Remove();
    }

    internal uint CallbackEvent(nint parameter) => versionFour ? (ushort)parameter : (uint)parameter;

    internal bool OpensMenu(uint callback, bool leftClickHasMenu) =>
        registered && !temporary && IsMenuCallback(callback, versionFour, leftClickHasMenu);

    internal static bool IsMenuCallback(uint callback, bool versionFour, bool leftClickHasMenu) =>
        callback == (versionFour ? PInvoke.WM_CONTEXTMENU : PInvoke.WM_RBUTTONUP) ||
        (leftClickHasMenu && IsPointerActivation(callback, versionFour));

    private static bool IsPointerActivation(uint callback, bool versionFour) =>
        callback == (versionFour ? PointerSelect : PInvoke.WM_LBUTTONUP);

    internal string? ActivationInput(uint callback) => !registered || temporary ? null : callback switch
    {
        _ when IsPointerActivation(callback, versionFour) => "pointer",
        KeyboardSelect when versionFour => "keyboard",
        _ => null
    };

    private void SetCallbackVersion()
    {
        var version = data;
        version.Anonymous.uVersion = PInvoke.NOTIFYICON_VERSION_4;
        versionFour = PInvoke.Shell_NotifyIcon(NOTIFY_ICON_MESSAGE.NIM_SETVERSION, in version);
    }

    internal void ReturnFocus()
    {
        if (registered && !temporary) PInvoke.Shell_NotifyIcon(NOTIFY_ICON_MESSAGE.NIM_SETFOCUS, in data);
    }

    internal bool TryGetBounds(out RECT bounds)
    {
        bounds = default;
        if (disposed || !registered || temporary) return false;
        var id = new NOTIFYICONIDENTIFIER { cbSize = (uint)sizeof(NOTIFYICONIDENTIFIER), hWnd = data.hWnd, uID = data.uID };
        return PInvoke.Shell_NotifyIconGetRect(in id, out bounds).Succeeded && bounds.right > bounds.left && bounds.bottom > bounds.top;
    }

    internal NotificationResult Notify(string title, string body)
    {
        if (disposed || owner == 0) return NotificationResult.Unavailable;
        if (!registered)
        {
            HICON icon = (HICON)defaultIcon;
            bool owned = false;
            if ((nint)icon == 0)
            {
                HICON shared = PInvoke.LoadIcon(default(HINSTANCE), new PCWSTR((char*)32512));
                icon = PInvoke.CopyIcon(shared);
                owned = (nint)icon != 0;
            }
            if ((nint)icon == 0) return NotificationResult.Unavailable;
            var candidate = NewData(icon);
            if (!PInvoke.Shell_NotifyIcon(NOTIFY_ICON_MESSAGE.NIM_ADD, &candidate))
            {
                if (owned) PInvoke.DestroyIcon(icon);
                return NotificationResult.Unavailable;
            }
            data = candidate;
            ownsIcon = owned;
            registered = true;
            temporary = true;
            SetCallbackVersion();
        }
        bool quiet = PInvoke.SHQueryUserNotificationState(out var state).Value >= 0 && state != QUERY_USER_NOTIFICATION_STATE.QUNS_ACCEPTS_NOTIFICATIONS;
        data.uFlags = NOTIFY_ICON_DATA_FLAGS.NIF_INFO;
        CopyText(title, data.szInfoTitle.AsSpan());
        CopyText(body, data.szInfo.AsSpan());
        bool submitted = PInvoke.Shell_NotifyIcon(NOTIFY_ICON_MESSAGE.NIM_MODIFY, in data);
        data.uFlags = BaseFlags;
        if (!submitted)
        {
            if (temporary) Remove();
            return NotificationResult.Unavailable;
        }
        if (temporary) PInvoke.SetTimer((HWND)owner, TimerId, 30000, null);
        return quiet ? NotificationResult.BannerMayBeHidden : NotificationResult.Submitted;
    }

    private NOTIFYICONDATAW NewData(HICON icon) => new()
    {
        cbSize = (uint)sizeof(NOTIFYICONDATAW), hWnd = (HWND)owner, uID = 1,
        uFlags = BaseFlags, uCallbackMessage = CallbackMessage, hIcon = icon
    };

    private static void CopyText(string source, Span<char> destination)
    {
        destination.Clear();
        int length = Math.Min(source.Length, destination.Length - 1);
        if (length > 0 && length < source.Length && char.IsHighSurrogate(source[length - 1])) length--;
        source.AsSpan(0, length).CopyTo(destination);
    }

    private void Remove()
    {
        if (temporary) PInvoke.KillTimer((HWND)owner, TimerId);
        if (registered) PInvoke.Shell_NotifyIcon(NOTIFY_ICON_MESSAGE.NIM_DELETE, in data);
        if (ownsIcon && (nint)data.hIcon != 0) PInvoke.DestroyIcon(data.hIcon);
        data = default;
        registered = temporary = ownsIcon = false;
        versionFour = false;
    }

    public void Dispose()
    {
        if (disposed) return;
        Remove();
        disposed = true;
    }
}
