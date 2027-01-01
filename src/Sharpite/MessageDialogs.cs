namespace Sharpite;

/// <summary>Specifies the logical buttons to display in a native message dialog.</summary>
public enum DialogMessageButtons
{
    /// <summary>Shows an OK button.</summary>
    Ok,
    /// <summary>Shows OK and Cancel buttons.</summary>
    OkCancel,
    /// <summary>Shows Yes and No buttons.</summary>
    YesNo,
    /// <summary>Shows Yes, No and Cancel buttons.</summary>
    YesNoCancel,
}

/// <summary>Identifies the action taken in a native message dialog, independently of its caption.</summary>
public enum DialogMessageResult
{
    /// <summary>The user chose Cancel or dismissed the dialog.</summary>
    Cancel,
    /// <summary>The user chose OK.</summary>
    Ok,
    /// <summary>The user chose Yes.</summary>
    Yes,
    /// <summary>The user chose No.</summary>
    No,
}

/// <summary>Configures the severity and buttons of a native message dialog.</summary>
public sealed record DialogMessageOptions
{
    /// <summary>Gets the button set. The default is OK.</summary>
    public DialogMessageButtons Buttons { get; init; }
    /// <summary>Gets the severity icon. The default is informational.</summary>
    public DialogMessageKind Severity { get; init; }
    /// <summary>Gets optional captions keyed by button role. Null or an empty map uses native captions.</summary>
    /// <remarks>A custom map must supply each role in the selected set. Each caption must be nonempty and contain at most 128 characters on one line.</remarks>
    public IReadOnlyDictionary<DialogMessageResult, string>? ButtonCaptions { get; init; }

    internal DialogMessageRequest Prepare(string title, string message)
    {
        DesktopInput.Text(title);
        DesktopInput.Text(message);
        if (!Enum.IsDefined(Severity)) throw new ArgumentOutOfRangeException(nameof(Severity));
        DialogMessageResult[] roles = Buttons switch
        {
            DialogMessageButtons.Ok => [DialogMessageResult.Ok],
            DialogMessageButtons.OkCancel => [DialogMessageResult.Ok, DialogMessageResult.Cancel],
            DialogMessageButtons.YesNo => [DialogMessageResult.Yes, DialogMessageResult.No],
            DialogMessageButtons.YesNoCancel => [DialogMessageResult.Yes, DialogMessageResult.No, DialogMessageResult.Cancel],
            _ => throw new ArgumentOutOfRangeException(nameof(Buttons)),
        };
        if (ButtonCaptions is null or { Count: 0 }) return new(title, message, Severity, roles, null);
        if (ButtonCaptions.Count != roles.Length)
            throw new ArgumentException("Supply a caption for each button in the selected set.", nameof(ButtonCaptions));
        var captions = new string[roles.Length];
        for (int i = 0; i < roles.Length; i++)
        {
            if (!ButtonCaptions.TryGetValue(roles[i], out var caption) || string.IsNullOrWhiteSpace(caption) ||
                caption.Length > 128 || caption.Any(c => char.IsControl(c) || c is '\u2028' or '\u2029'))
                throw new ArgumentException("Supply a nonempty single-line caption of up to 128 characters for each selected button.",
                    nameof(ButtonCaptions));
            captions[i] = caption;
        }
        return new(title, message, Severity, roles, captions);
    }
}

internal sealed record DialogMessageRequest(string Title, string Message, DialogMessageKind Severity,
    DialogMessageResult[] Roles, string[]? Captions);

public sealed partial class Window
{
    private bool messageDialogOpen;

    /// <summary>Shows an owned native message dialog with named button roles.</summary>
    /// <param name="title">The dialog title.</param>
    /// <param name="message">The plain-text message.</param>
    /// <param name="options">Optional button and severity configuration.</param>
    /// <returns>The selected button role, or <see cref="DialogMessageResult.Cancel"/> when dismissed.</returns>
    /// <remarks>Windows requires Common Controls version 6. The standard Sharpite application manifest enables this version.</remarks>
    public Task<DialogMessageResult> ShowMessageAsync(string title, string message, DialogMessageOptions? options = null)
    {
        var request = (options ?? new DialogMessageOptions()).Prepare(title, message);
        return app.OnUiAsync(() =>
        {
            // AppKit tracks the sheet and completes the task when it closes.
            if (OperatingSystem.IsMacOS()) return ShowMacButtonMessageOnUi(request);

            if (messageDialogOpen) throw new InvalidOperationException("This window already owns a message dialog.");
            messageDialogOpen = true;
            try
            {
                if (Native.Windows)
                    return Task.FromResult(WindowsDialogs.ShowButtonMessage(Native.sp_win32_window(Id), request));
                if (OperatingSystem.IsLinux())
                    return Task.FromResult(Native.ShowLinuxMessageButtons(Id, request));
                throw new PlatformNotSupportedException("Message dialogs with named buttons require a desktop adapter.");
            }
            finally { messageDialogOpen = false; }
        }).Unwrap();
    }
}
