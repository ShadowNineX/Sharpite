using System.Globalization;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.UI.WindowsAndMessaging;

namespace Sharpite;

[SupportedOSPlatform("windows10.0")]
// User32 copies the pinned label and accelerator buffers before their scopes end.
internal static unsafe class WindowsMenu // sonda-ignore: cs/unsafe-code
{
    internal static (nint Menu, nint Accelerators) Create(string labels, bool windowMenu)
    {
        HMENU root = windowMenu ? PInvoke.CreateMenu() : PInvoke.CreatePopupMenu();
        if ((nint)root == 0) return default;
        var levels = new List<HMENU> { root };
        var accelerators = new List<ACCEL>();
        HACCEL table = default;
        bool success = false;
        try
        {
            int index = 0;
            string[] lines = labels.Split('\n');
            for (int lineIndex = 0; lineIndex < lines.Length; lineIndex++)
            {
                string original = lines[lineIndex];
                // Native parsing ignores a trailing newline and an empty input.
                if (index == 0 && labels.Length == 0) break;
                if (lineIndex == lines.Length - 1 && original.Length == 0 && labels.EndsWith('\n')) break;
                string line = original.EndsWith('\r') ? original[..^1] : original;
                int depth = 0, flags = 0, modifiers = 0;
                string key = "", label = line;
                string[] fields = line.Split('\t', 5);
                if (fields.Length == 5)
                {
                    if (!int.TryParse(fields[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out depth) ||
                        !int.TryParse(fields[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out flags) ||
                        !int.TryParse(fields[2], NumberStyles.Integer, CultureInfo.InvariantCulture, out modifiers)) return default;
                    key = fields[3];
                    label = fields[4];
                }
                else if (line == "-") flags = 1;
                if (depth < 0 || depth >= levels.Count || index > 64000) return default;
                levels.RemoveRange(depth + 1, levels.Count - depth - 1);
                HMENU parent = levels[^1], sub = default;
                var itemFlags = (flags & 1) != 0 ? MENU_ITEM_FLAGS.MF_SEPARATOR : MENU_ITEM_FLAGS.MF_STRING;
                if ((flags & 16) != 0) itemFlags |= MENU_ITEM_FLAGS.MF_GRAYED;
                if ((flags & 8) != 0) itemFlags |= MENU_ITEM_FLAGS.MF_CHECKED;
                if ((flags & 2) != 0)
                {
                    sub = PInvoke.CreatePopupMenu();
                    if ((nint)sub == 0) return default;
                    itemFlags |= MENU_ITEM_FLAGS.MF_POPUP;
                }
                fixed (char* text = label)
                {
                    if (!PInvoke.AppendMenu(parent, itemFlags,
                        (nuint)((nint)sub != 0 ? (nint)sub : 1000 + index), text))
                    {
                        if ((nint)sub != 0) PInvoke.DestroyMenu(sub);
                        return default;
                    }
                }
                if ((flags & 4) != 0)
                {
                    MENUITEMINFOW info = new() { cbSize = (uint)sizeof(MENUITEMINFOW), fMask = MENU_ITEM_MASK.MIIM_DATA, dwItemData = 4 };
                    if (!PInvoke.SetMenuItemInfo(parent, (uint)(PInvoke.GetMenuItemCount(parent) - 1), true, &info)) return default;
                }
                if ((nint)sub != 0) levels.Add(sub);
                int vk = WindowsShortcuts.KeyCode(key);
                if (windowMenu && vk != 0 && (flags & (1 | 2 | 16)) == 0 && (modifiers & 8) == 0)
                {
                    var keys = ACCEL_VIRT_FLAGS.FVIRTKEY;
                    if ((modifiers & 1) != 0) keys |= ACCEL_VIRT_FLAGS.FALT;
                    if ((modifiers & 2) != 0) keys |= ACCEL_VIRT_FLAGS.FCONTROL;
                    if ((modifiers & 4) != 0) keys |= ACCEL_VIRT_FLAGS.FSHIFT;
                    accelerators.Add(new ACCEL { fVirt = keys, key = (ushort)vk, cmd = (ushort)(1000 + index) });
                }
                index++;
            }
            if (accelerators.Count != 0)
            {
                ACCEL[] values = accelerators.ToArray();
                fixed (ACCEL* items = values) table = PInvoke.CreateAcceleratorTable(items, values.Length);
                if ((nint)table == 0) return default;
            }
            success = true;
            return ((nint)root, (nint)table);
        }
        finally
        {
            if (!success) Destroy((nint)root, (nint)table);
        }
    }

    internal static void Destroy(nint menu, nint accelerators)
    {
        if (accelerators != 0) PInvoke.DestroyAcceleratorTable((HACCEL)accelerators);
        if (menu != 0) PInvoke.DestroyMenu((HMENU)menu);
    }

    internal static int Context(int id, string labels)
    {
        HWND hwnd = (HWND)Native.sp_win32_window(id);
        if ((nint)hwnd == 0) return -2;
        var (menu, accelerators) = Create(labels, false);
        if (menu == 0) return -2;
        try
        {
            if (!PInvoke.GetCursorPos(out var point)) return -2;
            PInvoke.SetForegroundWindow(hwnd);
            int selected = (int)PInvoke.TrackPopupMenu((HMENU)menu,
                TRACK_POPUP_MENU_FLAGS.TPM_RETURNCMD | TRACK_POPUP_MENU_FLAGS.TPM_NONOTIFY, point.X, point.Y, 0, hwnd, null);
            if (selected == 0 && Marshal.GetLastPInvokeError() != 0) return -2;
            return selected >= 1000 ? selected - 1000 : -1;
        }
        finally { Destroy(menu, accelerators); }
    }
}
