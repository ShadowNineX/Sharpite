using System.Buffers;
using System.IO.Pipelines;

namespace Sharpite;

// The webview pulls bytes through the native stream ABI while the HTTP content
// writes to a bounded pipe. Cancellation wakes either side waiting on the other.
internal sealed class HttpAssetBody : AssetBody
{
    private readonly Pipe pipe = new(new PipeOptions(pauseWriterThreshold: 2 * MaxChunk, resumeWriterThreshold: MaxChunk));
    private readonly CancellationTokenSource stop;
    private readonly Task producer;
    private readonly TaskCompletionSource closed = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly Lock readGate = new();
    private CancellationTokenSource? requestCancellation;
    private long position;
    private int disposing;

    internal override long Length { get; }
    internal Task Completion => closed.Task;

    internal HttpAssetBody(HttpResponseMessage response, long length, CancellationToken token)
    {
        Length = length;
        stop = CancellationTokenSource.CreateLinkedTokenSource(token);
        producer = Task.Run(() => ProduceAsync(response));
    }

    // Keep cancellation observable through the original handler token as
    // well as the token passed to its HttpContent serializer.
    internal void AttachRequestCancellation(CancellationTokenSource source) => requestCancellation = source;

    private async Task ProduceAsync(HttpResponseMessage response)
    {
        Exception? error = null;
        try
        {
            using (response)
            using (var output = new BodyOutput(pipe.Writer, Length, stop.Token))
            {
                await response.Content.CopyToAsync(output, stop.Token).ConfigureAwait(false);
                if (Length >= 0 && output.Position != Length)
                    throw new EndOfStreamException("Asset response ended before its declared length.");
            }
        }
        catch (Exception ex) { error = ex; }
        await pipe.Writer.CompleteAsync(error).ConfigureAwait(false);
    }

    internal override int Read(long offset, Span<byte> buffer)
    {
        lock (readGate)
        {
            if (disposing != 0 || stop.IsCancellationRequested || offset < position) return -1;
            if (Length >= 0 && offset >= Length) return offset == Length ? 0 : -1;
            if (buffer.IsEmpty) return 0;
            int capacity = Math.Min(buffer.Length, MaxChunk);
            if (Length >= 0) capacity = (int)Math.Min(capacity, Length - offset);
            try
            {
                while (true)
                {
                    if (!pipe.Reader.TryRead(out var result))
                        result = pipe.Reader.ReadAsync(stop.Token).AsTask().GetAwaiter().GetResult();
                    var data = result.Buffer;
                    long skip = Math.Min(offset - position, data.Length);
                    int count = (int)Math.Min(capacity, data.Length - skip);
                    if (count > 0) data.Slice(skip, count).CopyTo(buffer);
                    pipe.Reader.AdvanceTo(data.GetPosition(skip + count));
                    position += skip + count;
                    if (result.IsCanceled || stop.IsCancellationRequested) return -1;
                    if (count != 0) return count;
                    if (result.IsCompleted) return position == offset && Length < 0 ? 0 : -1;
                }
            }
            catch (Exception) { return -1; }
        }
    }

    public override void Dispose()
    {
        if (Interlocked.Exchange(ref disposing, 1) != 0) return;
        _ = CloseAsync();
    }

    private async Task CloseAsync()
    {
        try
        {
            await Task.WhenAll(stop.CancelAsync(), requestCancellation?.CancelAsync() ?? Task.CompletedTask).ConfigureAwait(false);
        }
        catch (AggregateException error) { Console.Error.WriteLine($"Sharpite asset cancellation failed ({error.GetType().Name})."); }
        finally
        {
            try
            {
                // Disposal may originate in a native UI callback while a read
                // is waiting for cancellation on the webview's worker thread.
                await Task.Run(() =>
                {
                    lock (readGate) pipe.Reader.Complete();
                }).ConfigureAwait(false);
                await producer.ConfigureAwait(false);
            }
            finally
            {
                stop.Dispose();
                closed.TrySetResult();
            }
        }
    }

    // PipeWriter.WriteAsync copies its whole argument before applying backpressure.
    // Split large application writes so even a single write stays bounded.
    private sealed class BodyOutput(PipeWriter writer, long length, CancellationToken stop) : Stream
    {
        private long written;
        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => written; set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => Write(buffer.AsSpan(offset, count));

        public override void Write(ReadOnlySpan<byte> buffer)
        {
            CheckLength(buffer.Length);
            while (!buffer.IsEmpty)
            {
                stop.ThrowIfCancellationRequested();
                int count = Math.Min(MaxChunk, buffer.Length);
                buffer[..count].CopyTo(writer.GetSpan(count));
                writer.Advance(count);
                var flush = writer.FlushAsync(stop);
                CheckFlush(flush.IsCompletedSuccessfully ? flush.Result : flush.AsTask().GetAwaiter().GetResult(), stop);
                written += count;
                buffer = buffer[count..];
            }
        }

        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken token) =>
            WriteAsync(buffer.AsMemory(offset, count), token).AsTask();

        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken token = default)
        {
            CheckLength(buffer.Length);
            using var linked = token.CanBeCanceled && token != stop ? CancellationTokenSource.CreateLinkedTokenSource(token, stop) : null;
            var cancellation = linked?.Token ?? stop;
            while (!buffer.IsEmpty)
            {
                cancellation.ThrowIfCancellationRequested();
                int count = Math.Min(MaxChunk, buffer.Length);
                CheckFlush(await writer.WriteAsync(buffer[..count], cancellation).ConfigureAwait(false), cancellation);
                written += count;
                buffer = buffer[count..];
            }
        }

        private void CheckLength(int count)
        {
            if (length >= 0 && count > length - written)
                throw new IOException("Asset response exceeded its declared length.");
        }

        private static void CheckFlush(FlushResult result, CancellationToken token)
        {
            if (result.IsCanceled || result.IsCompleted) throw new OperationCanceledException(token);
        }
    }
}
