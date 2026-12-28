namespace Sharpite;

public sealed partial class WindowOptions
{
    internal nint NativeOwnerHandle { get; private set; }
    internal int CooperativeOwnerProcessId { get; private set; }
    internal CancellationToken CooperativeOwnerLifetime { get; private set; }

    /// <summary>Makes this top-level Windows window owned by a trusted native window.</summary>
    /// <param name="owner">A nonzero top-level HWND created by the current process on the Sharpite UI thread.</param>
    /// <returns>This configuration.</returns>
    /// <remarks>The caller must keep the owner alive through window creation. Requires the Windows system webview.
    /// Destroying the native owner forces the owned window to close without its cancellable Closing event.
    /// Use the overload with an explicit lifetime for a cooperating owner on another thread or process.</remarks>
    public WindowOptions OwnedByNativeWindow(nint owner)
    {
        if (owner == 0) throw new ArgumentOutOfRangeException(nameof(owner));
        if (NativeChild is not null) throw new InvalidOperationException("A child window cannot also have an owner.");
        if (OwnerName is not null) throw new InvalidOperationException("Choose either a Sharpite owner or a native owner.");
        NativeOwnerHandle = owner;
        CooperativeOwnerProcessId = 0;
        CooperativeOwnerLifetime = default;
        return this;
    }

    /// <summary>Makes this top-level WebView2 window owned by a cooperating native UI thread or process.</summary>
    /// <param name="owner">A live top-level HWND on a UI thread that continues pumping messages.</param>
    /// <param name="expectedProcessId">The process ID supplied by the cooperating owner.</param>
    /// <param name="ownerLifetime">A signal that the owner cancels when its window is being retired or its process ends.</param>
    /// <returns>This configuration.</returns>
    /// <remarks>Keep the owner and its lifetime signal valid through window creation. Cancellation retires the
    /// Sharpite window on its own UI thread and bypasses its cancellable Closing event.</remarks>
    public WindowOptions OwnedByNativeWindow(nint owner, int expectedProcessId, CancellationToken ownerLifetime)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(expectedProcessId);
        if (!ownerLifetime.CanBeCanceled) throw new ArgumentException("Supply a cancellable owner lifetime.", nameof(ownerLifetime));
        OwnedByNativeWindow(owner);
        CooperativeOwnerProcessId = expectedProcessId;
        CooperativeOwnerLifetime = ownerLifetime;
        return this;
    }
}

public sealed partial class Window
{
    private readonly nint nativeOwnerHandle;
    private readonly int cooperativeOwnerProcessId;
    private readonly CancellationToken cooperativeOwnerLifetime;
    private CancellationTokenRegistration cooperativeOwnerRegistration;

    private void ObserveCooperativeNativeOwner()
    {
        if (cooperativeOwnerProcessId == 0 || !app.IsCurrentWindow(this)) return;
        cooperativeOwnerRegistration = cooperativeOwnerLifetime.UnsafeRegister(static (state, _) =>
        {
            var window = (Window)state!;
            window.app.Post(() =>
            {
                if (window.app.IsCurrentWindow(window) && OperatingSystem.IsWindowsVersionAtLeast(10, 0, 14393))
                    WindowsHost.RetireOwnedFrame(window.Id);
            });
        }, this);
    }

    internal void StopObservingCooperativeNativeOwner()
    {
        cooperativeOwnerRegistration.Unregister();
        cooperativeOwnerRegistration = default;
    }
}
