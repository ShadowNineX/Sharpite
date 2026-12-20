using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Text.Json;

namespace Sharpite;

public sealed partial class WindowOptions
{
    internal bool ClipboardImageRead { get; private set; }
    internal bool ClipboardImageWrite { get; private set; }

    /// <summary>Allows a local page to read images from the system clipboard.</summary>
    public WindowOptions AllowClipboardImageRead()
    {
        ClipboardImageRead = true;
        return this;
    }

    /// <summary>Allows a local page to replace the system clipboard with an image.</summary>
    public WindowOptions AllowClipboardImageWrite()
    {
        ClipboardImageWrite = true;
        return this;
    }
}

public sealed partial class SharpiteApp
{
    /// <summary>Reads an image from the system clipboard, or returns null when there is no image.</summary>
    public Task<ClipboardImage?> ReadClipboardImageAsync() => OnUiAsync(ReadClipboardImage);

    /// <summary>Replaces the system clipboard with an image.</summary>
    /// <param name="image">The image whose pixels will be copied.</param>
    public Task WriteClipboardImageAsync(ClipboardImage image)
    {
        ArgumentNullException.ThrowIfNull(image);
        return DispatchAsync(() => WriteClipboardImage(image));
    }

    internal static ClipboardImage? ReadClipboardImage()
    {
        if (OperatingSystem.IsWindowsVersionAtLeast(5, 1, 2600)) return WindowsClipboard.ReadImage();
        if (OperatingSystem.IsLinux() || OperatingSystem.IsMacOS()) return Native.ReadClipboardImage();
        throw new PlatformNotSupportedException();
    }

    internal static void WriteClipboardImage(ClipboardImage image)
    {
        if (OperatingSystem.IsWindowsVersionAtLeast(5, 1, 2600)) WindowsClipboard.WriteImage(image);
        else if (OperatingSystem.IsLinux() || OperatingSystem.IsMacOS()) Native.WriteClipboardImage(image);
        else throw new PlatformNotSupportedException();
    }
}

public sealed partial class Window
{
    private static readonly JsonElement EmptyClipboardReply = JsonSerializer.SerializeToElement((string?)null, BridgeJson.Default.String);

    private Export ResolveClipboardImage(DesktopMethod method, Document sender) =>
        new(null, true, (_, args, token) => UseClipboardUpload(method, sender, args, null, default, token))
        {
            BinaryIndex = method.BinaryIndex,
            InvokeInput = method.BinaryIndex < 0 ? null
                : (_, args, omitted, input, token) => UseClipboardUpload(method, sender, args, omitted, input, token),
            InvokeStream = method.Stream
                ? (_, args, omitted, _, token) => ReadClipboardImage(method, sender, args, omitted, token) : null,
        };

    private async IAsyncEnumerable<BindingValue> ReadClipboardImage(DesktopMethod method, Document sender, JsonElement args,
        string? omitted, [EnumeratorCancellation] CancellationToken token)
    {
        method.SuppliedCount(args.GetArrayLength(), omitted);
        if (Interlocked.Exchange(ref sender.ClipboardImageReading, 1) != 0) throw new BinaryLimitException();
        try
        {
            var image = await app.OnUiAsync(() =>
            {
                CheckClipboardSender(method, sender, token);
                var result = SharpiteApp.ReadClipboardImage();
                CheckClipboardSender(method, sender, token);
                return result;
            }).ConfigureAwait(false);
            if (image is null) yield break;

            var header = new byte[ClipboardImage.HeaderSize];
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
        finally { Volatile.Write(ref sender.ClipboardImageReading, 0); }
    }

    private async ValueTask<JsonElement> UseClipboardUpload(DesktopMethod method, Document sender, JsonElement args,
        string? omitted, BinaryInput input, CancellationToken token)
    {
        method.SuppliedCount(args.GetArrayLength(), omitted);
        return await app.OnUiAsync(() =>
        {
            CheckClipboardSender(method, sender, token);
            var pending = sender.ClipboardUpload;
            if (method.Name == DesktopMethod.ClipboardImageBegin)
            {
                if (pending?.Active == true) throw new BinaryLimitException();
                pending?.Dispose();
                var upload = new ClipboardImageUpload(args[0].GetInt32(), args[1].GetInt32(), sender.Time);
                sender.ClipboardUpload = upload;
                return JsonSerializer.SerializeToElement(upload.Id, BridgeJson.Default.String);
            }
            if (method.Name == DesktopMethod.ClipboardImageAbort)
            {
                if (pending is not null && pending.Id == args[0].GetString())
                {
                    pending.Dispose();
                    sender.ClipboardUpload = null;
                }
                return EmptyClipboardReply;
            }
            if (pending is null || pending.Id != args[0].GetString())
                throw new ArgumentException("The clipboard image upload is unavailable.");

            var image = pending.Append(args[1].GetInt32(), input.Bytes.Span);
            if (image is not null)
            {
                sender.ClipboardUpload = null;
                pending.Dispose();
                SharpiteApp.WriteClipboardImage(image);
            }
            return EmptyClipboardReply;
        }).ConfigureAwait(false);
    }

    private void CheckClipboardSender(DesktopMethod method, Document sender, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (document != sender || !PermitsRoute(method.Group, method.Name)) throw new OperationCanceledException();
    }
}

internal sealed class ClipboardImageUpload : IDisposable
{
    private readonly Lock gate = new();
    private readonly int width, height;
    private readonly ITimer expiry;
    private byte[]? pixels;
    private int written;

    internal ClipboardImageUpload(int width, int height, TimeProvider time)
    {
        this.width = width;
        this.height = height;
        pixels = new byte[ClipboardImage.ByteCount(width, height)];
        expiry = time.CreateTimer(static state => ((ClipboardImageUpload)state!).Expire(), this,
            TimeSpan.FromMinutes(2), Timeout.InfiniteTimeSpan);
    }

    internal string Id { get; } = Guid.NewGuid().ToString("N");
    internal bool Active { get { lock (gate) return pixels is not null; } }

    internal ClipboardImage? Append(int offset, ReadOnlySpan<byte> chunk)
    {
        lock (gate)
        {
            if (pixels is not { } target || offset != written || chunk.Length is 0 or > BinaryAssets.MaxInline ||
                chunk.Length > target.Length - written)
                throw new ArgumentException("Invalid clipboard image chunk.");
            chunk.CopyTo(target.AsSpan(written));
            written += chunk.Length;
            if (written != target.Length) return null;
            pixels = null;
            return ClipboardImage.FromOwned(width, height, target);
        }
    }

    private void Expire() { lock (gate) pixels = null; }

    public void Dispose()
    {
        expiry.Dispose();
        Expire();
    }
}
