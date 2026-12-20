using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Windows.Win32;
using Windows.Win32.Graphics.Imaging;
using Windows.Win32.System.Com;

namespace Sharpite;

// WIC's memory stream borrows the PNG buffer until all its COM references are released.
internal static unsafe class WindowsClipboardPng // sonda-ignore: cs/unsafe-code
{
    internal const int MaxInputSize = 128 * 1024 * 1024;
    private const int ApartmentAlreadySet = unchecked((int)0x80010106);

    [SupportedOSPlatform("windows6.0.6000")]
    internal static ClipboardImage? Decode(ReadOnlySpan<byte> png)
    {
        if (png.Length is < 33 or > MaxInputSize ||
            BinaryPrimitives.ReadUInt64BigEndian(png) != 0x89504e470d0a1a0aUL ||
            BinaryPrimitives.ReadUInt32BigEndian(png[8..]) != 13 || !png[12..16].SequenceEqual("IHDR"u8))
            return null;

        var width = BinaryPrimitives.ReadUInt32BigEndian(png[16..]);
        var height = BinaryPrimitives.ReadUInt32BigEndian(png[20..]);
        if (width == 0 || height == 0 || (ulong)width * height > ClipboardImage.MaxByteCount / 4u) return null;

        var apartment = PInvoke.CoInitializeEx(COINIT.COINIT_MULTITHREADED);
        if (apartment.Failed && apartment.Value != ApartmentAlreadySet) return null;
        try
        {
            fixed (byte* bytes = png)
                return DecodeFrame(bytes, (uint)png.Length, width, height);
        }
        catch (COMException) { return null; }
        finally { if (apartment.Succeeded) PInvoke.CoUninitialize(); }
    }

    [SupportedOSPlatform("windows6.0.6000")]
    private static ClipboardImage? DecodeFrame(byte* bytes, uint length, uint width, uint height)
    {
        IWICImagingFactory* factory = null;
        IWICStream* stream = null;
        IWICBitmapDecoder* decoder = null;
        IWICBitmapFrameDecode* frame = null;
        IWICFormatConverter* converter = null;
        try
        {
            PInvoke.CoCreateInstance(PInvoke.CLSID_WICImagingFactory, null, CLSCTX.CLSCTX_INPROC_SERVER, out factory)
                .ThrowOnFailure();
            factory->CreateStream(&stream);
            stream->InitializeFromMemory(bytes, length);
            PInvoke.CoCreateInstance(PInvoke.CLSID_WICPngDecoder, null, CLSCTX.CLSCTX_INPROC_SERVER, out decoder)
                .ThrowOnFailure();
            decoder->Initialize((IStream*)stream, WICDecodeOptions.WICDecodeMetadataCacheOnDemand);
            decoder->GetFrame(0, &frame);
            frame->GetSize(out var decodedWidth, out var decodedHeight);
            if (decodedWidth != width || decodedHeight != height) return null;

            var format = PInvoke.GUID_WICPixelFormat32bppRGBA;
            factory->CreateFormatConverter(&converter);
            converter->Initialize((IWICBitmapSource*)frame, &format, WICBitmapDitherType.WICBitmapDitherTypeNone,
                null, 0, WICBitmapPaletteType.WICBitmapPaletteTypeCustom);
            var rgba = new byte[ClipboardImage.ByteCount((int)width, (int)height)];
            converter->CopyPixels(null, width * 4, rgba);
            return ClipboardImage.FromOwned((int)width, (int)height, rgba);
        }
        finally
        {
            if (converter is not null) converter->Release();
            if (frame is not null) frame->Release();
            if (decoder is not null) decoder->Release();
            if (stream is not null) stream->Release();
            if (factory is not null) factory->Release();
        }
    }
}
