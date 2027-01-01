using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;

namespace Sharpite;

public sealed partial class Window
{
    private Task<DialogMessageResult> ShowMacButtonMessageOnUi(DialogMessageRequest request) =>
        Native.ShowMacButtonMessage(Id, request);
}

internal static partial class Native
{
    internal static unsafe Task<DialogMessageResult> ShowMacButtonMessage(int id, DialogMessageRequest request) // sonda-ignore: cs/unsafe-code -- Passes a static callback and a managed handle. AppKit consumes the handle only after accepting the sheet.
    {
        var buttons = request.Roles switch
        {
            [DialogMessageResult.Ok] => DialogMessageButtons.Ok,
            [DialogMessageResult.Ok, DialogMessageResult.Cancel] => DialogMessageButtons.OkCancel,
            [DialogMessageResult.Yes, DialogMessageResult.No] => DialogMessageButtons.YesNo,
            [DialogMessageResult.Yes, DialogMessageResult.No, DialogMessageResult.Cancel] => DialogMessageButtons.YesNoCancel,
            _ => throw new ArgumentException("Unsupported button set.", nameof(request)),
        };
        var captions = request.Captions is null ? null : string.Join('\n', request.Captions);
        var utf8 = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);
        utf8.GetByteCount(request.Title);
        utf8.GetByteCount(request.Message);
        if (captions is not null) utf8.GetByteCount(captions);

        var completion = new TaskCompletionSource<DialogMessageResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var context = GCHandle.Alloc(completion);
        bool accepted = false;
        try
        {
            accepted = sp_mac_message_buttons(id, request.Title, request.Message, (int)request.Severity,
                (int)buttons, captions, GCHandle.ToIntPtr(context), &CompleteMacButtonMessage) == 1;
            if (!accepted) throw new InvalidOperationException("The window could not present an AppKit message dialog.");
            return completion.Task;
        }
        catch (EntryPointNotFoundException ex)
        {
            throw new PlatformNotSupportedException("The native adapter does not support AppKit message dialogs with named buttons.", ex);
        }
        finally
        {
            if (!accepted) context.Free();
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void CompleteMacButtonMessage(nint context, int result)
    {
        var handle = GCHandle.FromIntPtr(context);
        var completion = (TaskCompletionSource<DialogMessageResult>)handle.Target!;
        handle.Free();
        if (result is >= (int)DialogMessageResult.Cancel and <= (int)DialogMessageResult.No)
            completion.TrySetResult((DialogMessageResult)result);
        else
            completion.TrySetException(new InvalidOperationException("AppKit returned an unknown message dialog result."));
    }

    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    [LibraryImport(Library, StringMarshalling = StringMarshalling.Utf8)]
    private static unsafe partial int sp_mac_message_buttons(int id, string title, string body, int severity, // sonda-ignore: cs/unsafe-code -- The native ABI requires a Cdecl callback.
        int buttons, string? captions, nint context, delegate* unmanaged[Cdecl]<nint, int, void> reply);
}
