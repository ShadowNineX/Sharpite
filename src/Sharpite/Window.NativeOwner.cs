namespace Sharpite;

public sealed partial class WindowOptions
{
    internal nint NativeOwnerHandle { get; private set; }

    /// <summary>Makes this top-level Windows window owned by a trusted native window.</summary>
    /// <param name="owner">A nonzero top-level HWND created by the current process on the Sharpite UI thread.</param>
    /// <returns>This configuration.</returns>
    /// <remarks>The caller must keep the owner alive through window creation. Requires the Windows system webview.
    /// Destroying the native owner forces the owned window to close without its cancellable Closing event.
    /// This does not create a child window or support cross-thread or cross-process ownership.</remarks>
    public WindowOptions OwnedByNativeWindow(nint owner)
    {
        if (owner == 0) throw new ArgumentOutOfRangeException(nameof(owner));
        if (NativeChild is not null) throw new InvalidOperationException("A child window cannot also have an owner.");
        if (OwnerName is not null) throw new InvalidOperationException("Choose either a Sharpite owner or a native owner.");
        NativeOwnerHandle = owner;
        return this;
    }
}

public sealed partial class Window
{
    private readonly nint nativeOwnerHandle;
}
