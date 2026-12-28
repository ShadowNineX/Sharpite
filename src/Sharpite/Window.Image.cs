using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Text.Json;

namespace Sharpite;

public sealed partial class WindowOptions
{
    internal bool ImageDecoding { get; private set; }

    /// <summary>Allows a local page to decode encoded images. Reading files also requires a file root grant.</summary>
    public WindowOptions AllowImageDecoding()
    {
        ImageDecoding = true;
        return this;
    }
}

public sealed partial class SharpiteApp
{
    // Keep at most one decoded image and its pending input in the active decoder per app.
    internal int DesktopImageDecoding;
}

internal sealed class InvalidDesktopImageException : Exception;

public sealed partial class Window
{
    private Export? ResolveImage(DesktopMethod method, Document sender)
    {
        if (method.Name == DesktopMethod.ImageFromFile && (!PermitsFiles ||
            !Options.FileRootGrants.Values.Any(grant => (grant & FileRootAccess.Read) != 0) &&
            !sender.PickedFiles.Allows(FileRootAccess.Read)))
            return null;
        return new(null, true, (_, _, _) => throw new ArgumentException("Expected an image stream."))
        {
            BinaryIndex = method.BinaryIndex,
            InvokeStream = (_, args, omitted, input, token) => DecodeImage(method, sender, args, omitted, input, token)
        };
    }

    private async IAsyncEnumerable<BindingValue> DecodeImage(DesktopMethod method, Document sender, JsonElement args,
        string? omitted, BinaryInput input, [EnumeratorCancellation] CancellationToken token)
    {
        method.SuppliedCount(args.GetArrayLength(), omitted);
        await app.DispatchAsync(() => CheckImageSender(sender, token)).ConfigureAwait(false);
        if (Interlocked.CompareExchange(ref app.DesktopImageDecoding, 1, 0) != 0) throw new BinaryLimitException();
        try
        {
            ReadOnlyMemory<byte> bytes = input.Bytes;
            if (method.Name == DesktopMethod.ImageFromFile)
            {
                var root = await FileRootFor(sender, Text(args[0]), FileRootAccess.Read, token).ConfigureAwait(false);
                bytes = await FileRoot.Read(root.Resolve(Text(args[1])), BinaryAssets.MaxValue, token).ConfigureAwait(false);
            }

            DesktopImage image;
            try { image = await Task.Run(() => DesktopImage.Decode(bytes.Span), token).ConfigureAwait(false); }
            catch (Exception error) when (error is InvalidDataException or EndOfStreamException)
            {
                throw new InvalidDesktopImageException();
            }
            await app.DispatchAsync(() => CheckImageSender(sender, token)).ConfigureAwait(false);

            var header = new byte[8];
            BinaryPrimitives.WriteInt32LittleEndian(header, image.Width);
            BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(4), image.Height);
            yield return new(default, new BinaryResult(header));
            for (int offset = 0; offset < image.Rgba.Length; offset += BinaryAssets.MaxInline)
            {
                token.ThrowIfCancellationRequested();
                var chunk = image.Rgba.Slice(offset, Math.Min(BinaryAssets.MaxInline, image.Rgba.Length - offset));
                yield return new(default, new BinaryResult(chunk));
            }
        }
        finally { Volatile.Write(ref app.DesktopImageDecoding, 0); }
    }

    private void CheckImageSender(Document sender, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (document != sender || !IsLocalDesktopPage || !Options.ImageDecoding) throw new OperationCanceledException();
    }
}
