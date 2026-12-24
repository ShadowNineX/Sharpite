using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.System.Memory;
using Windows.Win32.System.Ole;

namespace Sharpite;

[SupportedOSPlatform("windows5.1.2600")]
// Clipboard buffers are borrowed only while the global memory block is locked.
internal static unsafe partial class WindowsClipboard // sonda-ignore: cs/unsafe-code
{
    private const uint UnicodeText = (uint)CLIPBOARD_FORMAT.CF_UNICODETEXT;

    internal static string? Read()
    {
        Open(default);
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

    // Only acquiring the handle is retried. Never repeat EmptyClipboard or a data transfer:
    // another application may have published new content after an unsuccessful operation.
    private static void Open(HWND owner)
    {
        var error = ClipboardOpenRetry.TryOpen(() => PInvoke.OpenClipboard(owner)
            ? null : Marshal.GetLastPInvokeError(), static () => Thread.Sleep(10));
        if (error is int code)
            throw new InvalidOperationException($"Could not open the clipboard (Win32 error {code}).");
    }

    internal static void Write(string? text)
    {
        WriteEntries(text is null ? [] : [(UnicodeText, EncodeText(DesktopInput.Text(text)))]);
    }

    internal static void WriteFormats(string text, string? html, bool sensitive)
    {
        // Publish the exclusion format first, so text is never published without its marker.
        var plain = EncodeText(text);
        try
        {
            if (sensitive)
            {
                var marker = RegisteredFormat("ExcludeClipboardContentFromMonitorProcessing");
                WriteEntries([(marker, new byte[4]), (UnicodeText, plain)]);
            }
            else
            {
                var format = RegisteredFormat("HTML Format");
                WriteEntries([(format, EncodeHtml(html ?? throw new ArgumentNullException(nameof(html)))), (UnicodeText, plain)]);
            }
        }
        finally
        {
            if (sensitive) Array.Clear(plain);
        }
    }

    private static uint RegisteredFormat(string name)
    {
        var format = PInvoke.RegisterClipboardFormat(name);
        return format == 0 ? throw new InvalidOperationException("The clipboard format is unavailable.") : format;
    }

    private static byte[] EncodeText(string text)
    {
        var characters = MemoryMarshal.AsBytes(text.AsSpan());
        var bytes = new byte[checked(characters.Length + 2)];
        characters.CopyTo(bytes);
        return bytes;
    }

    internal static byte[] EncodeHtml(string fragment)
    {
        const string prefix = "<html><body><!--StartFragment-->";
        const string suffix = "<!--EndFragment--></body></html>";
        var startHtml = Header(0, 0, 0, 0).Length;
        var startFragment = startHtml + prefix.Length;
        var endFragment = startFragment + Encoding.UTF8.GetByteCount(fragment);
        var header = Header(startHtml, endFragment + suffix.Length, startFragment, endFragment);
        return Encoding.UTF8.GetBytes(string.Concat(header, prefix, fragment, suffix, "\0"));

        static string Header(int startHtml, int endHtml, int startFragment, int endFragment) =>
            FormattableString.Invariant($"Version:1.0\r\nStartHTML:{startHtml:D10}\r\nEndHTML:{endHtml:D10}\r\nStartFragment:{startFragment:D10}\r\nEndFragment:{endFragment:D10}\r\n");
    }

    private static void WriteEntries((uint Format, byte[] Bytes)[] entries)
    {
        var blocks = new HGLOBAL[entries.Length];
        bool replaced = false;
        var owner = Native.sp_win32_dispatch();
        if (owner == 0) throw new InvalidOperationException("The clipboard is unavailable.");
        bool open = false;
        try
        {
            for (int i = 0; i < entries.Length; i++)
            {
                var bytes = entries[i].Bytes;
                var memory = blocks[i] = PInvoke.GlobalAlloc(GLOBAL_ALLOC_FLAGS.GMEM_MOVEABLE, (nuint)bytes.Length);
                if (memory.IsNull) throw new OutOfMemoryException();
                var data = PInvoke.GlobalLock(memory);
                if (data is null) throw new InvalidOperationException("The clipboard is unavailable.");
                try { bytes.CopyTo(new Span<byte>(data, bytes.Length)); }
                finally { PInvoke.GlobalUnlock(memory); }
            }
            Open((HWND)owner);
            open = true;
            if (!PInvoke.EmptyClipboard()) throw new InvalidOperationException("The clipboard is unavailable.");
            replaced = true;
            for (int i = 0; i < entries.Length; i++)
            {
                if (PInvoke.SetClipboardData(entries[i].Format, (HANDLE)(nint)blocks[i]).IsNull)
                    throw new InvalidOperationException("The clipboard is unavailable.");
                blocks[i] = default; // Ownership transferred to Windows.
            }
        }
        catch
        {
            if (replaced) PInvoke.EmptyClipboard();
            throw;
        }
        finally
        {
            foreach (var block in blocks)
                if (!block.IsNull) PInvoke.GlobalFree(block);
            if (open) PInvoke.CloseClipboard();
        }
    }

}
