namespace Sharpite;

/// <summary>Transforms a store's canonical UTF-8 JSON object to and from file bytes.</summary>
/// <remarks>Codecs are trusted synchronous application code. Both input and output are limited to one MiB.</remarks>
public sealed class StoreCodec
{
    internal Func<ReadOnlyMemory<byte>, byte[]> Encode { get; }
    internal Func<ReadOnlyMemory<byte>, byte[]> Decode { get; }

    /// <summary>Creates a codec for a named store.</summary>
    /// <param name="encode">Transforms canonical JSON into file bytes.</param>
    /// <param name="decode">Transforms file bytes back into canonical JSON.</param>
    public StoreCodec(Func<ReadOnlyMemory<byte>, byte[]> encode, Func<ReadOnlyMemory<byte>, byte[]> decode)
    {
        Encode = encode ?? throw new ArgumentNullException(nameof(encode));
        Decode = decode ?? throw new ArgumentNullException(nameof(decode));
    }
}
