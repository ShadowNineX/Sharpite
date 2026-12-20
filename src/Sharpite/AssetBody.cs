namespace Sharpite;

internal abstract class AssetBody : IDisposable
{
    internal const int MaxChunk = 64 * 1024;
    // A negative length indicates an unknown representation length.
    internal abstract long Length { get; }
    // Returns a byte count, zero at EOF or -1 on failure.
    internal abstract int Read(long offset, Span<byte> buffer);
    public abstract void Dispose();
}
