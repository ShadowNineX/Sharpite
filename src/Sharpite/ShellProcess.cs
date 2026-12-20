using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Threading.Channels;

namespace Sharpite;

internal sealed record ShellStarted(string? Id, int Pid);
internal sealed record ShellExited(int ExitCode);

internal sealed class ShellProcess : IAsyncDisposable
{
    internal const int InputLimit = 64 * 1024;
    private const int CapturedOutputLimit = 4 * 1024 * 1024;
    private const int ChunkSize = 32 * 1024;
    private readonly Process process;
    private readonly Stream input;
    private readonly Stream output;
    private readonly Stream error;
    private readonly SemaphoreSlim inputGate = new(1, 1);
    private readonly object lifecycle = new();
    private readonly CancellationToken lifetime;
    private bool inputClosed;
    private bool disposed;

    internal ShellProcess(Process process, ShellAccess access, CancellationToken lifetime)
    {
        this.process = process;
        this.lifetime = lifetime;
        Access = access;
        input = process.StandardInput.BaseStream;
        output = process.StandardOutput.BaseStream;
        error = process.StandardError.BaseStream;
        if ((access & ShellAccess.Write) == 0) CloseInput();
    }

    internal ShellAccess Access { get; }
    internal int Pid => process.Id;

    internal async IAsyncEnumerable<BindingValue> ReadOutput(bool capture, [EnumeratorCancellation] CancellationToken token)
    {
        var channel = Channel.CreateBounded<ReadOnlyMemory<byte>>(8);
        using var stopping = CancellationTokenSource.CreateLinkedTokenSource(token);
        var pumping = stopping.Token;
        var total = 0;
        _ = CompleteAsync();
        try
        {
            await foreach (var bytes in channel.Reader.ReadAllAsync(token).ConfigureAwait(false))
                yield return new(default, new BinaryResult(bytes));
            await process.WaitForExitAsync(token).ConfigureAwait(false);
            yield return new(JsonSerializer.SerializeToElement(new ShellExited(process.ExitCode), DesktopJson.Default.ShellExited));
        }
        finally { await stopping.CancelAsync().ConfigureAwait(false); }

        async Task CompleteAsync()
        {
            await Task.WhenAll(PumpAsync(output, 0), PumpAsync(error, 1)).ConfigureAwait(false);
            channel.Writer.TryComplete();
        }

        async Task PumpAsync(Stream source, byte stream)
        {
            try
            {
                while (true)
                {
                    // The marker keeps bytes from both pipes on one ordered bridge stream.
                    var buffer = new byte[ChunkSize + 1];
                    buffer[0] = stream;
                    var count = await source.ReadAsync(buffer.AsMemory(1), pumping).ConfigureAwait(false);
                    if (count == 0) return;
                    if (capture && Interlocked.Add(ref total, count) > CapturedOutputLimit)
                        throw new BinaryLimitException();
                    await channel.Writer.WriteAsync(buffer.AsMemory(0, count + 1), pumping).ConfigureAwait(false);
                }
            }
            catch (Exception exception) { channel.Writer.TryComplete(exception); }
        }
    }

    internal async Task WriteAsync(ReadOnlyMemory<byte> bytes, bool close, CancellationToken token)
    {
        if (bytes.Length > InputLimit) throw new BinaryLimitException();
        using var write = CancellationTokenSource.CreateLinkedTokenSource(token, lifetime);
        await inputGate.WaitAsync(write.Token).ConfigureAwait(false);
        try
        {
            if (close) { CloseInput(); return; }
            if (inputClosed) throw new IOException("Command input is closed.");
            await input.WriteAsync(bytes, write.Token).ConfigureAwait(false);
            await input.FlushAsync(write.Token).ConfigureAwait(false);
        }
        finally { inputGate.Release(); }
    }

    private void CloseInput()
    {
        if (inputClosed) return;
        inputClosed = true;
        input.Dispose();
    }

    internal void Kill()
    {
        lock (lifecycle)
        {
            if (disposed || process.HasExited) return;
            try { process.Kill(entireProcessTree: true); }
            catch (InvalidOperationException) when (process.HasExited) { }
        }
    }

    public async ValueTask DisposeAsync()
    {
        try
        {
            Kill();
            await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
        }
        finally
        {
            lock (lifecycle)
            {
                disposed = true;
                input.Dispose();
                output.Dispose();
                error.Dispose();
                process.Dispose();
            }
        }
    }
}
