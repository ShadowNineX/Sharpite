using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Sharpite;

// Native clipboard ABI uses unmanaged callbacks and validates dimensions/length before copying.
internal static unsafe partial class Native // sonda-ignore: cs/unsafe-code
{
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    [LibraryImport(Library)]
    private static partial void sp_clipboard_read_image(nint context, delegate* unmanaged[Cdecl]<nint, int, int, int, byte*, int, void> reply);

    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    [LibraryImport(Library)]
    private static partial int sp_clipboard_write_image(int width, int height, byte* pixels, int length);

    internal static ClipboardImage? ReadClipboardImage()
    {
        var result = new ClipboardImageReply();
        var handle = GCHandle.Alloc(result);
        try { sp_clipboard_read_image(GCHandle.ToIntPtr(handle), &OnClipboardImage); }
        finally { handle.Free(); }
        if (result.Failed) throw new InvalidOperationException("The clipboard image is unavailable.");
        return result.Value;
    }

    internal static void WriteClipboardImage(ClipboardImage image)
    {
        fixed (byte* pixels = image.Rgba.Span)
            if (sp_clipboard_write_image(image.Width, image.Height, pixels, image.Rgba.Length) == 0)
                throw new InvalidOperationException("The clipboard is unavailable.");
    }

    private sealed class ClipboardImageReply
    {
        internal ClipboardImage? Value;
        internal bool Failed = true;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void OnClipboardImage(nint context, int status, int width, int height, byte* pixels, int length)
    {
        var result = (ClipboardImageReply)GCHandle.FromIntPtr(context).Target!;
        if (status == 0) { result.Failed = false; return; }
        if (status != 1 || pixels == null) return;
        try
        {
            if (length != ClipboardImage.ByteCount(width, height)) return;
            result.Value = ClipboardImage.FromOwned(width, height, new ReadOnlySpan<byte>(pixels, length).ToArray());
            result.Failed = false;
        }
        catch (Exception ex) when (ex is ArgumentException or OutOfMemoryException) { }
    }
}
