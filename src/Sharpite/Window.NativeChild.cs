namespace Sharpite;

internal readonly record struct NativeChildBounds(nint Parent, int X, int Y, int Width, int Height);

public sealed partial class WindowOptions
{
    internal NativeChildBounds? NativeChild { get; private set; }

    /// <summary>Embeds this window in a trusted native Windows parent.</summary>
    /// <param name="parent">A live non-Sharpite HWND on the current process UI thread.</param>
    /// <param name="x">Left edge relative to the parent client area in logical pixels.</param>
    /// <param name="y">Top edge relative to the parent client area in logical pixels.</param>
    /// <param name="width">Width in logical pixels.</param>
    /// <param name="height">Height in logical pixels.</param>
    /// <returns>This configuration.</returns>
    /// <remarks>Requires Windows WebView2. Keep the parent alive until the child closes.
    /// These bounds override <see cref="Size"/>. Destroying the parent forces closure without a cancellable
    /// Closing event. The host must update bounds when its layout or DPI changes. Cross-thread and
    /// cross-process parents are unsupported.</remarks>
    public WindowOptions EmbedInNativeWindow(nint parent, int x, int y, int width, int height)
    {
        if (parent == 0) throw new ArgumentOutOfRangeException(nameof(parent));
        DesktopInput.Size(width, height);
        if (OwnerName is not null || NativeOwnerHandle != 0)
            throw new InvalidOperationException("A child window cannot also have an owner.");
        NativeChild = new(parent, x, y, width, height);
        return this;
    }
}

public sealed partial class Window
{
    private readonly NativeChildBounds? nativeChild;

    /// <summary>Updates embedded child bounds relative to its parent client area in logical pixels.</summary>
    /// <param name="x">Left edge.</param><param name="y">Top edge.</param>
    /// <param name="width">Width.</param><param name="height">Height.</param>
    /// <returns>Whether the live native child accepted the bounds.</returns>
    public Task<bool> SetNativeChildBoundsAsync(int x, int y, int width, int height)
    {
        DesktopInput.Size(width, height);
        return app.OnUiAsync(() => Native.Windows && nativeChild is not null &&
            WindowsHost.Find(Id)?.SetNativeChildBounds(x, y, width, height) == true);
    }
}
