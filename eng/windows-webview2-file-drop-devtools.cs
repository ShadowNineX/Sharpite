using System.IO.Pipes;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Threading.Channels;

namespace Sharpite.Fixtures.FileDrop;

internal sealed partial class FileDropDevTools(SharpiteApp app, string nonce, CancellationToken cancellation) : IDisposable
{
    // The test process owns a single page and one private transport connection.
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void ReplyCallback(int id, int status, nint payload);

    private static readonly ReplyCallback Callback = OnReply;
    private static readonly nint CallbackAddress = Marshal.GetFunctionPointerForDelegate(Callback);
    private static FileDropDevTools? active;
    private readonly NamedPipeServerStream pipe = new("sharpite-file-drop-" + nonce, PipeDirection.InOut, 1,
        PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
    private readonly Channel<string> replies = Channel.CreateUnbounded<string>();
    private Task? serving;
    private nint hwnd;

    internal void Start(string title)
    {
        hwnd = FindWindow("SharpiteWindow", title);
        if (hwnd == 0) throw new InvalidOperationException("Could not find the fixture WebView2 window.");
        Marshal.ThrowExceptionForHR(Listen(hwnd, CallbackAddress));
        active = this;
        serving = Task.Run(ServeAsync);
    }

    private async Task ServeAsync()
    {
        try
        {
            await pipe.WaitForConnectionAsync(cancellation);
            using var reader = new StreamReader(pipe, leaveOpen: true);
            using var writer = new StreamWriter(pipe, leaveOpen: true) { AutoFlush = true };
            var send = SendAsync(writer);
            try
            {
                while (await reader.ReadLineAsync(cancellation) is { } line)
                {
                    using var request = JsonDocument.Parse(line);
                    var message = request.RootElement;
                    int id = message.GetProperty("id").GetInt32();
                    string method = message.GetProperty("method").GetString()!;
                    string parameters = message.TryGetProperty("params", out var value) ? value.GetRawText() : "{}";
                    if (id <= 0 || method is not ("Runtime.evaluate" or "DOM.getDocument" or "DOM.querySelector" or
                        "DOM.setFileInputFiles" or "Input.dispatchDragEvent" or "Input.setInterceptDrags" or "Input.dispatchMouseEvent"))
                        throw new InvalidDataException("The file-drop probe received an unexpected DevTools request.");
                    app.Dispatch(() => Invoke(id, method, parameters));
                }
            }
            finally
            {
                replies.Writer.TryComplete();
                await send;
            }
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
        catch (IOException) when (!pipe.IsConnected || cancellation.IsCancellationRequested) { }
    }

    private async Task SendAsync(StreamWriter writer)
    {
        await foreach (var reply in replies.Reader.ReadAllAsync(cancellation))
            await writer.WriteLineAsync(reply.AsMemory(), cancellation);
    }

    private void Invoke(int id, string method, string parameters)
    {
        int status = Call(hwnd, id, method, parameters, CallbackAddress);
        if (status != 0) QueueError(id, status);
    }

    private static void OnReply(int id, int status, nint payload)
    {
        if (active is not { } target) return;
        if (status != 0)
        {
            target.QueueError(id, status);
            return;
        }
        try
        {
            using var document = JsonDocument.Parse(Marshal.PtrToStringUTF8(payload) ?? "{}");
            string message = id == 0
                ? JsonSerializer.Serialize(new { method = "Input.dragIntercepted", @params = document.RootElement })
                : JsonSerializer.Serialize(new { id, result = document.RootElement });
            target.replies.Writer.TryWrite(message);
        }
        catch (JsonException) { target.QueueError(id, unchecked((int)0x8007000D)); }
    }

    private void QueueError(int id, int status) => replies.Writer.TryWrite(JsonSerializer.Serialize(
        new { id, error = $"WebView2 DevTools failed with HRESULT 0x{status:X8}." }));

    public void Dispose()
    {
        if (active == this)
        {
            active = null;
            Stop();
        }
        try { serving?.GetAwaiter().GetResult(); }
        finally { pipe.Dispose(); }
    }

    [LibraryImport("user32.dll", EntryPoint = "FindWindowW", StringMarshalling = StringMarshalling.Utf16)]
    private static partial nint FindWindow(string windowClass, string title);

    [LibraryImport("sharpite_native", EntryPoint = "sp_fixture_devtools_listen")]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    private static partial int Listen(nint window, nint reply);

    [LibraryImport("sharpite_native", EntryPoint = "sp_fixture_devtools_call", StringMarshalling = StringMarshalling.Utf16)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    private static partial int Call(nint window, int id, string method, string parameters, nint reply);

    [LibraryImport("sharpite_native", EntryPoint = "sp_fixture_devtools_stop")]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    private static partial void Stop();
}
