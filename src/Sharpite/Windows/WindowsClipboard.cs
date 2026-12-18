using System.Runtime.Versioning;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.System.Memory;
using Windows.Win32.System.Ole;

namespace Sharpite;

[SupportedOSPlatform("windows5.1.2600")]
// Clipboard text is borrowed only while the global memory block is locked.
internal static unsafe class WindowsClipboard // sonda-ignore: cs/unsafe-code
{
    private const uint UnicodeText = (uint)CLIPBOARD_FORMAT.CF_UNICODETEXT;

    internal static string? Read()
    {
        if (!PInvoke.OpenClipboard(default)) throw new InvalidOperationException("The clipboard is unavailable.");
        try
        {
            var handle = PInvoke.GetClipboardData(UnicodeText);
            if (handle.IsNull) return null;
            var memory = (HGLOBAL)(nint)handle;
            var size = PInvoke.GlobalSize(memory);
            if (size < 2 || size / 2 > int.MaxValue) throw new InvalidOperationException("Invalid clipboard text size.");
            var data = (char*)PInvoke.GlobalLock(memory);
            if (data is null) throw new InvalidOperationException("The clipboard is unavailable.");
            try
            {
                var span = new ReadOnlySpan<char>(data, checked((int)(size / 2)));
                var end = span.IndexOf('\0');
                if (end < 0) throw new InvalidOperationException("Clipboard text is not terminated.");
                return new string(span[..end]);
            }
            finally { PInvoke.GlobalUnlock(memory); }
        }
        finally { PInvoke.CloseClipboard(); }
    }

    internal static void Write(string? text)
    {
        if (text is not null) DesktopInput.Text(text);
        var owner = Native.sp_win32_dispatch();
        if (owner == 0 || !PInvoke.OpenClipboard((HWND)owner)) throw new InvalidOperationException("The clipboard is unavailable.");
        HGLOBAL memory = default;
        try
        {
            if (text is not null)
            {
                var size = checked(((nuint)text.Length + 1) * 2);
                memory = PInvoke.GlobalAlloc(GLOBAL_ALLOC_FLAGS.GMEM_MOVEABLE, size);
                if (memory.IsNull) throw new OutOfMemoryException();
                var data = (char*)PInvoke.GlobalLock(memory);
                if (data is null) throw new InvalidOperationException("The clipboard is unavailable.");
                try { text.AsSpan().CopyTo(new Span<char>(data, text.Length)); data[text.Length] = '\0'; }
                finally { PInvoke.GlobalUnlock(memory); }
            }
            if (!PInvoke.EmptyClipboard()) throw new InvalidOperationException("The clipboard is unavailable.");
            if (text is not null)
            {
                if (PInvoke.SetClipboardData(UnicodeText, (HANDLE)(nint)memory).IsNull)
                    throw new InvalidOperationException("The clipboard is unavailable.");
                memory = default; // Ownership transferred to Windows.
            }
        }
        finally
        {
            if (!memory.IsNull) PInvoke.GlobalFree(memory);
            PInvoke.CloseClipboard();
        }
    }

}
