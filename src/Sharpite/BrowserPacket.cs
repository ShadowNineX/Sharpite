using System.Text;

namespace Sharpite;

// Must match rust/chromium/src/wire.rs. Shared desktop events reuse the native ABI.
internal enum BrowserCommand
{
    Ready = 3, Message = 4, Committed = 11, Failed, Provisional, Lost = 19, DocumentTitleChanged = 30,
    Open = 100, Asset, Resize, Close, Send, Reload, Zoom, Back, Forward, Print, Inspect, Clear, History, Fatal, Finalizing,
    Paint, Input, Cursor, Upload, FileAsset, AssetBodyRead, AssetBodyRelease, AssetMiddleware, AssetMiddlewareCancel,
    Navigate, OpenWithoutJavaScript
}

internal readonly record struct BrowserPacket(BrowserCommand Command, int WindowId, int Number, string Text, byte[] Data)
{
    internal const int MaxText = 4 * 1024 * 1024;
    internal const int MaxAsset = 64 * 1024 * 1024;
    private static void CheckLengths(int first, int second)
    {
        if (first is < 0 or > MaxText || second is < 0 or > MaxAsset)
            throw new InvalidDataException("Invalid Chromium message length.");
    }

    internal static BrowserPacket Read(BinaryReader reader)
    {
        var command = (BrowserCommand)reader.ReadInt32();
        var id = reader.ReadInt32();
        var number = reader.ReadInt32();
        var first = reader.ReadInt32();
        var second = reader.ReadInt32();
        CheckLengths(first, second);
        if (command == BrowserCommand.Upload && second > BinaryAssets.MaxValue)
            throw new InvalidDataException("Invalid Chromium upload length.");
        if (command == BrowserCommand.FileAsset && second > 8192)
            throw new InvalidDataException("Invalid Chromium asset request length.");
        if (command is BrowserCommand.AssetBodyRead or BrowserCommand.AssetBodyRelease &&
            (first > 32 || second != 0))
            throw new InvalidDataException("Invalid Chromium file stream request length.");
        if (command == BrowserCommand.AssetMiddleware &&
            (first > 65536 + 34 + AssetMiddleware.HeaderLimit || second > AssetMiddleware.BodyLimit))
            throw new InvalidDataException("Invalid Chromium middleware request length.");
        if (command == BrowserCommand.AssetMiddlewareCancel && (first != 0 || second != 0))
            throw new InvalidDataException("Invalid Chromium middleware cancellation.");
        if (command == BrowserCommand.DocumentTitleChanged && (number != 0 || second != 0))
            throw new InvalidDataException("Invalid Chromium document title event.");
        var text = new byte[first];
        var data = new byte[second];
        reader.BaseStream.ReadExactly(text);
        reader.BaseStream.ReadExactly(data);
        return new(command, id, number, Encoding.UTF8.GetString(text), data);
    }

    internal void Write(BinaryWriter writer)
    {
        var text = Encoding.UTF8.GetBytes(Text);
        CheckLengths(text.Length, Data.Length);
        writer.Write((int)Command);
        writer.Write(WindowId);
        writer.Write(Number);
        writer.Write(text.Length);
        writer.Write(Data.Length);
        writer.Write(text);
        writer.Write(Data);
        writer.Flush();
    }
}
