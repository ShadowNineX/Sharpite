using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Sharpite;

internal static partial class Native
{
    internal static DialogMessageResult ShowLinuxMessageButtons(int id, DialogMessageRequest request)
    {
        var buttons = request.Roles switch
        {
            [DialogMessageResult.Ok] => DialogMessageButtons.Ok,
            [DialogMessageResult.Ok, DialogMessageResult.Cancel] => DialogMessageButtons.OkCancel,
            [DialogMessageResult.Yes, DialogMessageResult.No] => DialogMessageButtons.YesNo,
            [DialogMessageResult.Yes, DialogMessageResult.No, DialogMessageResult.Cancel] => DialogMessageButtons.YesNoCancel,
            _ => throw new InvalidOperationException("Unknown message button set."),
        };
        var captions = request.Captions;
        int response;
        try
        {
            response = sp_linux_message_buttons(id, request.Title, request.Message, (int)request.Severity, (int)buttons,
                captions?.ElementAtOrDefault(0), captions?.ElementAtOrDefault(1), captions?.ElementAtOrDefault(2));
        }
        catch (EntryPointNotFoundException ex)
        {
            throw new PlatformNotSupportedException("The Linux desktop adapter does not support named message buttons.", ex);
        }
        var result = (DialogMessageResult)response;
        if (result == DialogMessageResult.Cancel || request.Roles.Contains(result)) return result;
        throw new InvalidOperationException("The Linux desktop message dialog failed or returned an unknown button.");
    }

    [LibraryImport(Library, StringMarshalling = StringMarshalling.Utf8)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    private static partial int sp_linux_message_buttons(int id, string title, string message, int severity, int buttons,
        string? first, string? second, string? third);
}
