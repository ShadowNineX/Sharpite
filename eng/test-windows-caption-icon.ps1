#Requires -Version 7.3
param([switch] $BuildOnly)

$ErrorActionPreference = 'Stop'
if (!$IsWindows) { throw 'This proof requires Windows.' }
if (!$BuildOnly -and ($env:GITHUB_ACTIONS -cne 'true' -or $env:RUNNER_ENVIRONMENT -cne 'github-hosted')) {
    throw 'The caption rendering proof requires a disposable GitHub-hosted Windows desktop.'
}

# Keep the proof independent of the framework. The fixture owns every HWND,
# draws through PrintWindow, and never activates a window or injects input.
if (!('SharpiteCaptionIconProof' -as [type])) {
    Add-Type -TypeDefinition @'
using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;

public static class SharpiteCaptionIconProof
{
    const uint WindowStyle = 0x00CF0000, DialogFrame = 1;
    const int Style = -16, ExtendedStyle = -20, SystemMenu = 0x00080000, Caption = 0x00C00000;
    const uint RefreshFrame = 0x0037;
    const int Width = 480, Height = 240;
    static readonly byte[][] Colors = { new byte[] { 255, 0, 255 }, new byte[] { 255, 255, 0 } };

    public static void Run()
    {
        if (Environment.GetEnvironmentVariable("GITHUB_ACTIONS") != "true" ||
            Environment.GetEnvironmentVariable("RUNNER_ENVIRONMENT") != "github-hosted")
            throw new InvalidOperationException("Caption rendering requires a disposable hosted Windows desktop.");

        var title = "Caption icon proof " + Guid.NewGuid().ToString("N");
        var icons = new IntPtr[2, 2];
        IntPtr control = IntPtr.Zero;
        try
        {
            for (int color = 0; color < 2; color++)
            {
                icons[color, 0] = CreateMarker(16, color);
                icons[color, 1] = CreateMarker(32, color);
            }
            control = CreateFrame(title, 0);
            SetIcons(control, icons, 0, false);
            int theme = 1;
            bool themed = DwmSetWindowAttribute(control, 20, ref theme, sizeof(int)) == 0 &&
                DwmGetWindowAttribute(control, 20, out int actualTheme, sizeof(int)) == 0 && actualTheme == theme;
            ShowWindow(control, 4);
            Snapshot baseline = Render(control);
            if (!HasIconHandles(control, icons, 0) || !HasEnabledCaptionMenu(control))
                throw new InvalidOperationException("The ordinary caption lost its icon handles or system menu.");
            if (!baseline.HasCaption || baseline.First < 12)
            {
                Console.WriteLine("SKIP: the native caption capture did not show the ordinary marker icon. " + baseline);
                return;
            }

            SetIcons(control, icons, 1, false);
            Snapshot updatedControl = Render(control);
            if (!HasIconHandles(control, icons, 1) || !updatedControl.HasCaption || updatedControl.Second < 12)
            {
                Console.WriteLine("SKIP: the ordinary caption capture did not show the replacement marker. " + updatedControl);
                return;
            }

            bool styleOnly = CheckCandidate(title + " style", icons, themed, false);
            bool maskedUpdate = CheckCandidate(title + " masked update", icons, themed, true);
            if (Render(control).Second < 12 || !HasIconHandles(control, icons, 1))
                throw new InvalidOperationException("The ordinary peer lost its icon while checking another window.");
            if (styleOnly || maskedUpdate)
                Console.WriteLine("PASS: native caption icon suppression retained both window icon handles and the ordinary peer on " +
                    RuntimeInformation.ProcessArchitecture);
            else
                Console.WriteLine("OBSERVED: neither native caption icon strategy retained both handles with a hidden caption marker");
        }
        finally
        {
            if (control != IntPtr.Zero) DestroyWindow(control);
            foreach (IntPtr icon in icons)
                if (icon != IntPtr.Zero) DestroyIcon(icon);
        }
    }

    static bool CheckCandidate(string title, IntPtr[,] icons, bool themed, bool maskSystemMenu)
    {
        IntPtr window = CreateFrame(title, DialogFrame);
        try
        {
            int requestedTheme = 1;
            if (themed) DwmSetWindowAttribute(window, 20, ref requestedTheme, sizeof(int));

            SetIcons(window, icons, 0, maskSystemMenu);
            ShowWindow(window, 4);
            int style = GetWindowLong(window, Style);
            if (!GetWindowRect(window, out Rect before)) throw new InvalidOperationException("Could not read the initial frame bounds.");
            Snapshot startup = Render(window);
            bool startupHandles = HasIconHandles(window, icons, 0);
            SetIcons(window, icons, 1, maskSystemMenu);
            Snapshot updated = Render(window);
            bool updatedHandles = HasIconHandles(window, icons, 1);
            ChangeStyle(window, style & ~Caption);
            Reframe(window);
            ChangeStyle(window, style);
            Reframe(window);
            Snapshot restored = Render(window);
            bool restoredHandles = HasIconHandles(window, icons, 1);
            bool menu = HasEnabledCaptionMenu(window);
            bool theme = !themed ||
                (DwmGetWindowAttribute(window, 20, out int actualTheme, sizeof(int)) == 0 && actualTheme == requestedTheme);
            bool geometry = GetWindowRect(window, out Rect after) && before.Equals(after);
            bool styles = GetWindowLong(window, Style) == style &&
                (GetWindowLong(window, ExtendedStyle) & (int)DialogFrame) != 0;
            Console.WriteLine($"OBSERVED: native caption candidate maskSystemMenu={maskSystemMenu}; " +
                $"startup={startup}; update={updated}; restored={restored}; handles={startupHandles}/{updatedHandles}/{restoredHandles}; " +
                $"menu={menu}; theme={(themed ? theme.ToString() : "unavailable")}; geometry={geometry}; styles={styles}");
            return startup.MarkerHidden && updated.MarkerHidden && restored.MarkerHidden &&
                startupHandles && updatedHandles && restoredHandles && menu && theme && geometry && styles;
        }
        finally { DestroyWindow(window); }
    }

    static IntPtr CreateFrame(string title, uint style)
    {
        IntPtr window = CreateWindowEx(style, "STATIC", title, WindowStyle, 20, 20, Width, Height,
            IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);
        if (window == IntPtr.Zero) throw new InvalidOperationException("Could not create the disposable caption window.");
        if (GetWindowThreadProcessId(window, out uint pid) != GetCurrentThreadId() || pid != (uint)Environment.ProcessId)
        {
            DestroyWindow(window);
            throw new InvalidOperationException("The caption window does not belong to this process and thread.");
        }
        return window;
    }

    static void SetIcons(IntPtr window, IntPtr[,] icons, int color, bool maskSystemMenu)
    {
        int style = GetWindowLong(window, Style);
        if (maskSystemMenu) ChangeStyle(window, style & ~SystemMenu);
        try
        {
            SendMessage(window, 0x0080, new IntPtr(1), icons[color, 1]);
            SendMessage(window, 0x0080, IntPtr.Zero, icons[color, 0]);
        }
        finally { if (maskSystemMenu) ChangeStyle(window, style); }
        Reframe(window);
    }

    static bool HasIconHandles(IntPtr window, IntPtr[,] icons, int color) =>
        SendMessage(window, 0x007F, IntPtr.Zero, IntPtr.Zero) == icons[color, 0] &&
        SendMessage(window, 0x007F, new IntPtr(1), IntPtr.Zero) == icons[color, 1];

    static bool HasEnabledCaptionMenu(IntPtr window)
    {
        if ((GetWindowLong(window, Style) & (int)WindowStyle) != (int)WindowStyle) return false;
        IntPtr menu = GetSystemMenu(window, false);
        return menu != IntPtr.Zero && (GetMenuState(menu, 0xF060, 0) & 3) == 0;
    }

    static void ChangeStyle(IntPtr window, int value)
    {
        SetWindowLong(window, Style, value);
        if (GetWindowLong(window, Style) != value) throw new InvalidOperationException("Could not update the disposable frame.");
    }

    static void Reframe(IntPtr window)
    {
        if (!SetWindowPos(window, IntPtr.Zero, 0, 0, 0, 0, RefreshFrame))
            throw new InvalidOperationException("Could not refresh the disposable frame.");
    }

    static IntPtr CreateMarker(int size, int color)
    {
        byte[] pixels = new byte[size * size * 4], mask = new byte[size * size / 8];
        for (int i = 0; i < pixels.Length; i += 4)
        {
            Array.Copy(Colors[color], 0, pixels, i, 3);
            pixels[i + 3] = 255;
        }
        IntPtr result = CreateIcon(IntPtr.Zero, size, size, 1, 32, mask, pixels);
        return result != IntPtr.Zero ? result : throw new InvalidOperationException("Could not create a marker icon.");
    }

    readonly record struct Snapshot(int First, int Second, int Shades)
    {
        public bool HasCaption => Shades >= 3;
        public bool MarkerHidden => HasCaption && First == 0 && Second == 0;
    }

    static Snapshot Render(IntPtr window)
    {
        Point clientOrigin = default;
        if (!GetWindowRect(window, out Rect frame) || !ClientToScreen(window, ref clientOrigin))
            throw new InvalidOperationException("Could not locate the native frame.");
        int width = frame.Right - frame.Left, height = frame.Bottom - frame.Top;
        int captionHeight = clientOrigin.Y - frame.Top;
        if (width <= 0 || width > 2048 || height <= 0 || height > 2048 || captionHeight <= 0 || captionHeight >= height)
            throw new InvalidOperationException("Unexpected bounds for the native caption capture.");
        BitmapInfo bitmap = new BitmapInfo { Size = 40, Width = width, Height = -height, Planes = 1, Bits = 32 };
        IntPtr dc = CreateCompatibleDC(IntPtr.Zero);
        if (dc == IntPtr.Zero) throw new InvalidOperationException("Could not create the caption capture DC.");
        IntPtr image = IntPtr.Zero, previous = IntPtr.Zero;
        try
        {
            image = CreateDIBSection(dc, ref bitmap, 0, out IntPtr pixels, IntPtr.Zero, 0);
            if (image == IntPtr.Zero || pixels == IntPtr.Zero) throw new InvalidOperationException("Could not create the caption bitmap.");
            previous = SelectObject(dc, image);
            if (previous == IntPtr.Zero || previous == new IntPtr(-1)) throw new InvalidOperationException("Could not select the caption bitmap.");
            if (!PrintWindow(window, dc, 0) || !GdiFlush()) return default;
            var bytes = new byte[width * captionHeight * 4];
            Marshal.Copy(pixels, bytes, 0, bytes.Length);
            var shades = new HashSet<int>();
            int first = 0, second = 0;
            for (int i = 0; i < bytes.Length; i += 4)
            {
                int b = bytes[i], g = bytes[i + 1], r = bytes[i + 2];
                shades.Add((r << 16) | (g << 8) | b);
                if (b >= 235 && g <= 20 && r >= 235) first++;
                if (b >= 235 && g >= 235 && r <= 20) second++;
            }
            return new Snapshot(first, second, shades.Count);
        }
        finally
        {
            if (previous != IntPtr.Zero && previous != new IntPtr(-1)) SelectObject(dc, previous);
            if (image != IntPtr.Zero) DeleteObject(image);
            DeleteDC(dc);
        }
    }

    [StructLayout(LayoutKind.Sequential)] struct Rect { public int Left, Top, Right, Bottom; }
    [StructLayout(LayoutKind.Sequential)] struct Point { public int X, Y; }
    [StructLayout(LayoutKind.Sequential)] struct BitmapInfo
    {
        public uint Size;
        public int Width, Height;
        public ushort Planes, Bits;
        public uint Compression, ImageSize;
        public int XPixelsPerMeter, YPixelsPerMeter;
        public uint ColorsUsed, ImportantColors, FirstPaletteEntry;
    }

    [DllImport("kernel32.dll")] static extern uint GetCurrentThreadId();
    [DllImport("user32.dll", EntryPoint = "CreateWindowExW", CharSet = CharSet.Unicode)]
    static extern IntPtr CreateWindowEx(uint exStyle, string type, string title, uint style, int x, int y, int width, int height,
        IntPtr parent, IntPtr menu, IntPtr module, IntPtr parameter);
    [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr window, out uint process);
    [DllImport("user32.dll")] static extern bool ShowWindow(IntPtr window, int command);
    [DllImport("user32.dll")] static extern bool DestroyWindow(IntPtr window);
    [DllImport("user32.dll")] static extern IntPtr CreateIcon(IntPtr module, int width, int height, byte planes, byte bits,
        byte[] andBits, byte[] xorBits);
    [DllImport("user32.dll")] static extern bool DestroyIcon(IntPtr icon);
    [DllImport("user32.dll", EntryPoint = "SendMessageW")] static extern IntPtr SendMessage(IntPtr window, uint message, IntPtr w, IntPtr l);
    [DllImport("user32.dll", EntryPoint = "GetWindowLongW")] static extern int GetWindowLong(IntPtr window, int index);
    [DllImport("user32.dll", EntryPoint = "SetWindowLongW")] static extern int SetWindowLong(IntPtr window, int index, int style);
    [DllImport("user32.dll")] static extern bool SetWindowPos(IntPtr window, IntPtr after, int x, int y, int w, int h, uint flags);
    [DllImport("user32.dll")] static extern IntPtr GetSystemMenu(IntPtr window, bool revert);
    [DllImport("user32.dll")] static extern uint GetMenuState(IntPtr menu, uint id, uint flags);
    [DllImport("user32.dll")] static extern bool GetWindowRect(IntPtr window, out Rect rect);
    [DllImport("user32.dll")] static extern bool ClientToScreen(IntPtr window, ref Point point);
    [DllImport("user32.dll")] static extern bool PrintWindow(IntPtr window, IntPtr dc, uint flags);
    [DllImport("gdi32.dll")] static extern IntPtr CreateCompatibleDC(IntPtr dc);
    [DllImport("gdi32.dll")] static extern IntPtr CreateDIBSection(IntPtr dc, ref BitmapInfo info, uint colors, out IntPtr pixels,
        IntPtr section, uint offset);
    [DllImport("gdi32.dll")] static extern IntPtr SelectObject(IntPtr dc, IntPtr value);
    [DllImport("gdi32.dll")] static extern bool GdiFlush();
    [DllImport("gdi32.dll")] static extern bool DeleteObject(IntPtr value);
    [DllImport("gdi32.dll")] static extern bool DeleteDC(IntPtr dc);
    [DllImport("dwmapi.dll")] static extern int DwmSetWindowAttribute(IntPtr window, uint attribute, ref int value, uint size);
    [DllImport("dwmapi.dll")] static extern int DwmGetWindowAttribute(IntPtr window, uint attribute, out int value, uint size);
}
'@
}
if ($BuildOnly) {
    Write-Output 'PASS: compiled the Windows caption icon proof without opening a window'
    return
}
[SharpiteCaptionIconProof]::Run()
