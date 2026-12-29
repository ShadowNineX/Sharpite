using System.Buffers.Binary;
using System.Runtime.Versioning;
using System.Security.Cryptography;

namespace Sharpite;

// Transport owners authenticate the peer, enforce a deadline and close the streams when either side fails.
[SupportedOSPlatform("windows")]
internal static class WindowsMachineBrokerProtocol
{
    private const byte Version = 1;
    private const int HeaderSize = 14;
    private const int ReadyReceiptSize = 16;

    private enum Frame : byte { Envelope = 1, Package = 2, Ready = 3, Commit = 4, Abort = 5 }

    // The returned value says which decision was sent. It gives no installation or restart result.
    internal static async Task<bool> SendAsync(Stream fromBroker, Stream toBroker, ReadOnlyMemory<byte> signedEnvelope,
        long signedSize, Stream packageSource, Func<CancellationToken, ValueTask<bool>> decide, CancellationToken token)
    {
        if (signedEnvelope.Length is 0 or > UpdateManifest.MaximumEnvelopeBytes || signedSize <= 0)
            throw InvalidFrame();
        await WriteHeaderAsync(toBroker, Frame.Envelope, signedEnvelope.Length, token).ConfigureAwait(false);
        await toBroker.WriteAsync(signedEnvelope, token).ConfigureAwait(false);
        await WriteHeaderAsync(toBroker, Frame.Package, signedSize, token).ConfigureAwait(false);
        await WindowsMachineMsiStage.CopyExactAsync(packageSource, toBroker, signedSize, token).ConfigureAwait(false);
        await toBroker.FlushAsync(token).ConfigureAwait(false);

        var (status, size) = await ReadHeaderAsync(fromBroker, token).ConfigureAwait(false);
        if (status != Frame.Ready || size != ReadyReceiptSize) throw InvalidFrame();
        var receipt = new byte[ReadyReceiptSize];
        await fromBroker.ReadExactlyAsync(receipt, token).ConfigureAwait(false);
        var commit = await decide(token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        await WriteControlAsync(toBroker, commit ? Frame.Commit : Frame.Abort, receipt, token).ConfigureAwait(false);
        return commit;
    }

    // Exactly one prepared stage is transferred to the caller on Commit. An Abort returns null.
    internal static async Task<TStage?> ReceiveAsync<TStage>(Stream fromClient, Stream toClient, WindowsMachineUpdatePolicy policy,
        Func<ReadOnlyMemory<byte>, Stream, CancellationToken, Task<TStage>> prepare, CancellationToken token)
        where TStage : class, IDisposable
    {
        var (kind, size) = await ReadHeaderAsync(fromClient, token).ConfigureAwait(false);
        if (kind != Frame.Envelope || size is <= 0 or > UpdateManifest.MaximumEnvelopeBytes) throw InvalidFrame();
        var envelope = new byte[(int)size];
        await fromClient.ReadExactlyAsync(envelope, token).ConfigureAwait(false);
        var verified = WindowsMachineMsiUpdate.VerifiedRequest.Authenticate(policy, envelope);

        (kind, size) = await ReadHeaderAsync(fromClient, token).ConfigureAwait(false);
        if (kind != Frame.Package || size != verified.Size) throw InvalidFrame();
        using var package = new PackageFrame(fromClient, size);
        TStage? pending = null;
        try
        {
            pending = await prepare(envelope, package, token).ConfigureAwait(false);
            if (pending is null || !package.Complete) throw InvalidFrame();
            token.ThrowIfCancellationRequested();

            // A prequeued Commit cannot guess the receipt for a verified stage that was not ready yet.
            var readyReceipt = RandomNumberGenerator.GetBytes(ReadyReceiptSize);
            await WriteControlAsync(toClient, Frame.Ready, readyReceipt, token).ConfigureAwait(false);
            (kind, size) = await ReadHeaderAsync(fromClient, token).ConfigureAwait(false);
            if (kind is not (Frame.Commit or Frame.Abort) || size != ReadyReceiptSize) throw InvalidFrame();
            var receipt = new byte[ReadyReceiptSize];
            await fromClient.ReadExactlyAsync(receipt, token).ConfigureAwait(false);
            if (!CryptographicOperations.FixedTimeEquals(readyReceipt, receipt)) throw InvalidFrame();
            token.ThrowIfCancellationRequested();
            if (kind == Frame.Abort) return null;

            var committed = pending;
            pending = null;
            return committed;
        }
        finally { pending?.Dispose(); }
    }

    private static async ValueTask<(Frame Kind, long Size)> ReadHeaderAsync(Stream source, CancellationToken token)
    {
        var bytes = new byte[HeaderSize];
        await source.ReadExactlyAsync(bytes, token).ConfigureAwait(false);
        if (!bytes.AsSpan(0, 4).SequenceEqual("SPUP"u8) || bytes[4] != Version) throw InvalidFrame();
        return ((Frame)bytes[5], BinaryPrimitives.ReadInt64LittleEndian(bytes.AsSpan(6)));
    }

    private static ValueTask WriteHeaderAsync(Stream target, Frame kind, long size, CancellationToken token)
    {
        var bytes = new byte[HeaderSize];
        "SPUP"u8.CopyTo(bytes);
        bytes[4] = Version;
        bytes[5] = (byte)kind;
        BinaryPrimitives.WriteInt64LittleEndian(bytes.AsSpan(6), size);
        return target.WriteAsync(bytes, token);
    }

    private static async ValueTask WriteControlAsync(Stream target, Frame kind, byte[] receipt, CancellationToken token)
    {
        await WriteHeaderAsync(target, kind, receipt.Length, token).ConfigureAwait(false);
        await target.WriteAsync(receipt, token).ConfigureAwait(false);
        await target.FlushAsync(token).ConfigureAwait(false);
    }

    private static InvalidDataException InvalidFrame() => new("Invalid Windows machine broker frame or handoff sequence.");

    private sealed class PackageFrame(Stream source, long remaining) : Stream
    {
        private bool disposed;

        internal bool Complete => remaining == 0;
        public override bool CanRead => !disposed;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

        public override int Read(Span<byte> buffer)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            var requested = (int)Math.Min(buffer.Length, remaining);
            return requested == 0 ? 0 : Advance(source.Read(buffer[..requested]), requested);
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            cancellationToken.ThrowIfCancellationRequested();
            var requested = (int)Math.Min(buffer.Length, remaining);
            return requested == 0 ? 0 : Advance(await source.ReadAsync(buffer[..requested], cancellationToken).ConfigureAwait(false), requested);
        }

        private int Advance(int read, int requested)
        {
            if (read == 0) throw new EndOfStreamException("The machine update package frame ended before the signed byte count.");
            if (read < 0 || read > requested) throw InvalidFrame();
            remaining -= read;
            return read;
        }

        protected override void Dispose(bool disposing)
        {
            disposed = true;
            base.Dispose(disposing);
        }

        public override void Flush() => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
