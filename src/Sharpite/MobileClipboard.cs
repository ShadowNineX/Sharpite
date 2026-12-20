namespace Sharpite;

/// <summary>Clipboard operations a mobile host can grant independently.</summary>
[Flags]
public enum MobileClipboardAccess
{
    /// <summary>No clipboard operations.</summary>
    None = 0,
    /// <summary>Read text from the system clipboard.</summary>
    ReadText = 1,
    /// <summary>Copy plain text to the system clipboard.</summary>
    WriteText = 2,
    /// <summary>Copy text with the platform's sensitive clipboard option.</summary>
    WriteSensitiveText = 4,
    /// <summary>Clear the system clipboard.</summary>
    Clear = 8,
    /// <summary>All mobile clipboard operations.</summary>
    All = ReadText | WriteText | WriteSensitiveText | Clear
}

/// <summary>The mobile clipboard grant excludes the requested operation.</summary>
public sealed class MobileClipboardDeniedException() : JsException("clipboard_denied", "This clipboard operation is not enabled.");

/// <summary>The mobile host is inactive or its system clipboard is unavailable.</summary>
public sealed class MobileClipboardUnavailableException() : JsException("clipboard_unavailable", "The system clipboard is unavailable.");

/// <summary>Provides authorized text operations on the system clipboard while the mobile host is active.</summary>
public interface IMobileClipboard
{
    /// <summary>Returns the first item's plain text, or null if no text is available.</summary>
    [JsThrows<MobileClipboardDeniedException>, JsThrows<MobileClipboardUnavailableException>]
    Task<string?> ReadTextAsync(CancellationToken cancellationToken = default);

    /// <summary>Replaces the clipboard with plain text.</summary>
    [JsThrows<MobileClipboardDeniedException>, JsThrows<MobileClipboardUnavailableException>]
    Task WriteTextAsync(string text, CancellationToken cancellationToken = default);

    /// <summary>Replaces the clipboard with text and requests the platform's sensitive clipboard behavior.</summary>
    /// <remarks>Android marks the preview as sensitive. iOS keeps the item on this device.</remarks>
    [JsThrows<MobileClipboardDeniedException>, JsThrows<MobileClipboardUnavailableException>]
    Task WriteSensitiveTextAsync(string text, CancellationToken cancellationToken = default);

    /// <summary>Clears the clipboard. Android API 24 to 27 replaces it with empty text.</summary>
    [JsThrows<MobileClipboardDeniedException>, JsThrows<MobileClipboardUnavailableException>]
    Task ClearAsync(CancellationToken cancellationToken = default);
}

internal abstract class MobileClipboard : IMobileClipboard
{
    private readonly MobileClipboardAccess access;

    protected MobileClipboard(MobileClipboardAccess access)
    {
        if ((access & ~MobileClipboardAccess.All) != 0) throw new ArgumentOutOfRangeException(nameof(access));
        this.access = access;
    }

    public Task<string?> ReadTextAsync(CancellationToken cancellationToken) =>
        RunAsync(MobileClipboardAccess.ReadText, ReadText, cancellationToken);

    public Task WriteTextAsync(string text, CancellationToken cancellationToken) =>
        WriteAsync(text, sensitive: false, cancellationToken);

    public Task WriteSensitiveTextAsync(string text, CancellationToken cancellationToken) =>
        WriteAsync(text, sensitive: true, cancellationToken);

    public Task ClearAsync(CancellationToken cancellationToken) => RunAsync(MobileClipboardAccess.Clear, () =>
    {
        Clear();
        return true;
    }, cancellationToken);

    private Task WriteAsync(string text, bool sensitive, CancellationToken cancellationToken) =>
        RunAsync(sensitive ? MobileClipboardAccess.WriteSensitiveText : MobileClipboardAccess.WriteText, () =>
        {
            ArgumentNullException.ThrowIfNull(text);
            WriteText(text, sensitive);
            return true;
        }, cancellationToken);

    private Task<T> RunAsync<T>(MobileClipboardAccess operation, Func<T> work, CancellationToken cancellationToken)
    {
        if ((access & operation) == 0) throw new MobileClipboardDeniedException();
        return InvokeAsync(() =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            return work();
        });
    }

    protected abstract Task<T> InvokeAsync<T>(Func<T> work);
    protected abstract string? ReadText();
    protected abstract void WriteText(string text, bool sensitive);
    protected abstract void Clear();
}
