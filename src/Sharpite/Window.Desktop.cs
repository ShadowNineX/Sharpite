using System.ComponentModel;
using System.Text.Json.Serialization;

namespace Sharpite;

/// <summary>A snapshot of a native window and its webview.</summary>
/// <param name="Name">The unique application window name.</param>
/// <param name="Title">The title set by the application.</param>
/// <param name="X">Desktop X coordinate, in physical pixels on Windows.</param>
/// <param name="Y">Desktop Y coordinate, in physical pixels on Windows.</param>
/// <param name="Width">Window width in logical pixels.</param>
/// <param name="Height">Window height in logical pixels.</param>
/// <param name="IsVisible">Whether the window is shown.</param>
/// <param name="IsFocused">Whether the window is active.</param>
/// <param name="IsMinimized">Whether the window is minimized.</param>
/// <param name="IsMaximized">Whether the window is maximized.</param>
/// <param name="IsFullscreen">Whether the window is fullscreen.</param>
/// <param name="IsAlwaysOnTop">Whether the window requests topmost placement.</param>
/// <param name="IsResizable">Whether interactive resizing is enabled.</param>
/// <param name="Zoom">Webview zoom percentage.</param>
/// <param name="CanGoBack">Whether navigation history has an earlier entry.</param>
/// <param name="CanGoForward">Whether navigation history has a later entry.</param>
public sealed record WindowState(string Name, string Title, int X, int Y, int Width, int Height,
    bool IsVisible, bool IsFocused, bool IsMinimized, bool IsMaximized, bool IsFullscreen,
    bool IsAlwaysOnTop, bool IsResizable, int Zoom, bool CanGoBack, bool CanGoForward)
{
    /// <summary>The native frame configuration outside fullscreen, or null when the backend cannot report it.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? IsDecorated { get; init; }
}

public sealed partial class Window
{
    private bool changeQueued;
    private WindowState? lastState;
    private (int Width, int Height) minimum, maximum;
    private WindowSizeConstraints? contentSizeLimits;
    private string? currentTitle;

    /// <summary>Occurs on the UI thread when the window state changes. Rapid changes are coalesced.</summary>
    public event Action<WindowState>? StateChanged;
    /// <summary>Occurs before a user close or a call to <see cref="Close"/>. Set Cancel to prevent closing or hiding.</summary>
    /// <remarks>App shutdown and failed loads bypass cancellation.</remarks>
    public event EventHandler<CancelEventArgs>? Closing;
    /// <summary>Occurs after this window has been removed from the application.</summary>
    public event Action? Closed;

    internal bool CancelClose()
    {
        var args = new CancelEventArgs();
        Closing?.Invoke(this, args);
        return args.Cancel;
    }

    internal void RaiseClosed()
    {
        RetireWindowsMoveEvents();
        RetireLinuxX11MoveEvents();
        StopObservingCooperativeNativeOwner();
        ReleaseHostBrowserDownloads();
        Closed?.Invoke();
    }

    internal void ApplyOptions()
    {
        if (IsMacNotch)
        {
            // A notch panel owns its frame, placement and background.
            ConfigureFileDrops();
            return;
        }
        if (Options.ContentSizeLimits is { } limits) ApplySizeConstraints(limits);
        else
        {
            if (Options.Minimum != default) SetMinSize(Options.Minimum.Width, Options.Minimum.Height);
            if (Options.Maximum != default) SetMaxSize(Options.Maximum.Width, Options.Maximum.Height);
        }
        if (Options.Origin is { } position) SetPosition(position.X, position.Y);
        if (Options.Centered) Center();
        if (ShouldApplyStartupTopmost) SetAlwaysOnTop(true);
        if (Options.FixedSize) SetResizable(false);
        ConfigureFeatures();
        var restored = RestoreConfiguredStateOnStartup();
        if (Options.StartFullscreen && !restored.HasFlag(WindowStateParts.Fullscreen)) SetFullscreen(true);
    }

    internal void QueueStateChange()
    {
        var remember = Options.RememberedParts != WindowStateParts.None;
        // Keep the last normal bounds even if move and maximize notifications are coalesced.
        if (remember && app.IsUiThread && !restoringPlacement && TryInspect(out var observed))
            TrackPlacement(Snapshot(observed), observed.Fullscreen == SimpleFullscreenState);
        if (changeQueued || (!remember && StateChanged is null && document?.ObservesWindow != true)) return;
        changeQueued = true;
        app.Post(() =>
        {
            changeQueued = false;
            if (!TryInspect(out var info)) return;
            var state = Snapshot(info);
            if (remember) TrackPlacement(state, info.Fullscreen == SimpleFullscreenState);
            if (state == lastState) return;
            lastState = state;
            document?.WindowChanged(state);
            StateChanged?.Invoke(state);
        });
    }

    private int browserZoom = 100;
    private int browserHistory;

    internal void SetBrowserHistory(int history)
    {
        browserHistory = history;
        QueueStateChange();
    }

    private WindowState Snapshot(NativeWindowInfo i) => new(Name, currentTitle ?? Options.Caption,
        i.X, i.Y, i.Width, i.Height, i.Visible != 0, i.Focused != 0, i.Minimized != 0,
        i.Maximized != 0, i.Fullscreen != 0, i.Topmost != 0, i.Resizable != 0,
        app.Chromium is null ? i.Zoom : browserZoom,
        app.Chromium is null ? i.CanBack != 0 : (browserHistory & 1) != 0,
        app.Chromium is null ? i.CanForward != 0 : (browserHistory & 2) != 0)
    {
        IsDecorated = GetDecorations()
    };

    private bool? GetDecorations()
    {
        if (Native.Windows) return WindowsHost.Find(Id)?.Decorated;
        return Native.sp_control(Id, WindowControl.DecorationsQuery, 0, 0, "") switch
        {
            1 => true,
            2 => false,
            _ => null
        };
    }

    private bool IsBorderless => !(GetDecorations() ?? !Options.Frameless);

    /// <summary>Requests that the desktop pass pointer input through this window to the window below.</summary>
    /// <param name="ignore">Enable pass-through, or disable it to restore pointer input.</param>
    /// <remarks>Keep a recovery action outside the page. Keyboard focus is configured independently.</remarks>
    public void SetIgnoreCursorEvents(bool ignore) => app.Dispatch(() => Extra(Feature.IgnoreCursorEvents, ignore ? 1 : 0));

    /// <summary>Changes whether the desktop window accepts keyboard focus.</summary>
    /// <param name="focusable">Allow this window to become focused.</param>
    /// <remarks>Restoring focus eligibility does not activate the window.</remarks>
    public void SetFocusable(bool focusable) => app.Dispatch(() => Extra(Feature.Focusable, focusable ? 1 : 0));

    /// <summary>Switches between the native window frame and a borderless window.</summary>
    /// <param name="enabled">Whether native decorations should be shown outside fullscreen.</param>
    /// <remarks>The desktop may apply the frame change when the window leaves fullscreen.</remarks>
    public void SetDecorations(bool enabled) => app.Dispatch(() =>
    {
        if (!ApplyDecorations(enabled)) throw new PlatformNotSupportedException("Window decorations are unavailable.");
    });

    private bool ApplyDecorations(bool enabled)
    {
        var accepted = Native.Windows ? WindowsHost.Find(Id)?.Control(WindowControl.Decorations, enabled ? 1 : 0, 0) == true :
            Native.sp_control(Id, WindowControl.Decorations, enabled ? 1 : 0, 0, "") != 0;
        if (!accepted) return false;
        if (IsLocalDesktopPage) document?.UpdateBorderlessControls(IsBorderless);
        QueueStateChange();
        return true;
    }

    private bool TryInspect(out NativeWindowInfo info)
    {
        if (Native.sp_inspect(Id, out info) == 0) return false;
        if (OperatingSystem.IsWindowsVersionAtLeast(10, 0, 14393)) return WindowsWindow.Inspect(Id, ref info);
        return !OperatingSystem.IsWindows();
    }

    private const int SimpleFullscreenState = 2;

    private NativeWindowInfo InspectNative() => !TryInspect(out var i)
        ? throw new InvalidOperationException("The window is no longer available.") : i;

    private WindowState Inspect() => Snapshot(InspectNative());

    /// <summary>Reads the current native window and webview state on the UI thread.</summary>
    public Task<WindowState> GetStateAsync() => app.OnUiAsync(Inspect);

    private void Control(WindowControl command, int a = 0, int b = 0, string text = "")
    {
        if (app.Chromium is { } browser && command is WindowControl.Zoom or WindowControl.Back or WindowControl.Forward or WindowControl.Print)
        {
            browser.Send(command switch
            {
                WindowControl.Zoom => BrowserCommand.Zoom,
                WindowControl.Back => BrowserCommand.Back,
                WindowControl.Forward => BrowserCommand.Forward,
                _ => BrowserCommand.Print
            }, Id, a);
            if (command == WindowControl.Zoom) browserZoom = a;
        }
        else if (OperatingSystem.IsWindows() && command is >= WindowControl.Title and <= WindowControl.Topmost)
        {
            if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 14393) || !WindowsWindow.Control(Id, command, a, b, text))
                throw new InvalidOperationException($"Window operation '{command}' is unavailable.");
        }
        else if (Native.Windows && command is >= WindowControl.Resizable and <= WindowControl.MaxSize)
        {
            if (WindowsHost.Find(Id)?.Control(command, a, b) != true)
                throw new InvalidOperationException($"Window operation '{command}' is unavailable.");
        }
        else if (Native.sp_control(Id, command, a, b, text) == 0)
            throw new InvalidOperationException($"Window operation '{command}' is unavailable.");
        QueueStateChange();
    }

    /// <summary>Updates the native window title.</summary>
    public void SetTitle(string title)
    {
        DesktopInput.Text(title);
        app.Dispatch(() =>
        {
            Control(WindowControl.Title, text: title);
            currentTitle = title;
        });
    }

    /// <summary>Requests a window size in logical pixels.</summary>
    public void SetSize(int width, int height)
    {
        DesktopInput.Size(width, height);
        app.Dispatch(() => Control(WindowControl.Size, width, height));
    }

    /// <summary>Sets the minimum logical size. Use zero for both dimensions to remove the limit.</summary>
    public void SetMinSize(int width, int height) => SetLimit(true, width, height);

    /// <summary>Sets the maximum logical size. Use zero for both dimensions to remove the limit.</summary>
    public void SetMaxSize(int width, int height) => SetLimit(false, width, height);

    /// <summary>Replaces all size constraints on the content area. Each dimension is independent.</summary>
    /// <param name="constraints">The limits in logical pixels, or null to remove all configured limits.</param>
    public void SetSizeConstraints(WindowSizeConstraints? constraints = null)
    {
        var limits = constraints.GetValueOrDefault();
        limits.Validate();
        app.Dispatch(() => ApplySizeConstraints(limits));
    }

    private void ApplySizeConstraints(WindowSizeConstraints limits)
    {
        var accepted = Native.Windows ? WindowsHost.Find(Id)?.SetSizeConstraints(limits) == true
            : !OperatingSystem.IsWindows() && Native.sp_set_size_constraints(Id, limits.MinWidth ?? 0,
                limits.MinHeight ?? 0, limits.MaxWidth ?? 0, limits.MaxHeight ?? 0) != 0;
        if (!accepted) throw new InvalidOperationException("Window size constraints are unavailable.");
        contentSizeLimits = limits;
        minimum = maximum = default;
        QueueStateChange();
    }

    private void SetLimit(bool min, int width, int height)
    {
        if ((width, height) != default) DesktopInput.Size(width, height);
        app.Dispatch(() =>
        {
            if (contentSizeLimits is { } limits)
            {
                var next = limits.WithPair(min, width, height);
                next.Validate();
                ApplySizeConstraints(next);
                return;
            }
            var limit = (width, height);
            DesktopInput.Bounds(min ? limit : minimum, min ? maximum : limit);
            Control(min ? WindowControl.MinSize : WindowControl.MaxSize, width, height);
            if (min) minimum = limit;
            else maximum = limit;
        });
    }

    /// <summary>Requests a desktop position. Wayland compositors may ignore this request.</summary>
    public void SetPosition(int x, int y) => app.Dispatch(() => Control(WindowControl.Position, x, y));
    /// <summary>Requests centering on the current display.</summary>
    public void Center() => app.Dispatch(() => Control(WindowControl.Center));
    /// <summary>Requests a work-area or tray-relative position on the UI thread.</summary>
    /// <param name="anchor">The desired alignment with the display or the application's tray icon.</param>
    /// <param name="constrain">Keep the window in the work area when its size permits.</param>
    /// <returns>Whether the desktop accepted the request. Unavailable geometry or unsupported placement returns false.</returns>
    public Task<bool> PlaceAsync(WindowAnchor anchor, bool constrain = true)
    {
        if (!Enum.IsDefined(anchor)) throw new ArgumentOutOfRangeException(nameof(anchor));
        return app.OnUiAsync(() => Place(anchor, constrain));
    }

    private bool Place(WindowAnchor anchor, bool constrain)
    {
        if (!TryInspect(out var state) || state.Minimized != 0 || state.Maximized != 0 || state.Fullscreen != 0) return false;
        bool accepted;
        if (OperatingSystem.IsWindowsVersionAtLeast(10, 0, 14393)) accepted = WindowsWindow.Place(Id, anchor, constrain);
        else if (OperatingSystem.IsWindows() || Native.sp_placement_geometry(Id, WindowPositioner.UsesTray(anchor) ? 1 : 0, out var geometry) == 0)
            return false;
        else
        {
            var (x, y) = WindowPositioner.Locate(anchor, geometry, constrain);
            accepted = Native.sp_control(Id, WindowControl.Position, x, y, "") != 0;
        }
        if (accepted) QueueStateChange();
        return accepted;
    }

    /// <summary>Requests activation and keyboard focus.</summary>
    public void Focus() => app.Dispatch(() => Control(WindowControl.Focus));
    /// <summary>Requests placement above ordinary windows.</summary>
    public void SetAlwaysOnTop(bool enabled) => app.Dispatch(() => Control(WindowControl.Topmost, enabled ? 1 : 0));
    /// <summary>Reads the window's bottom placement state.</summary>
    /// <returns>The reported state, or null if the window or platform is unavailable.</returns>
    public Task<bool?> GetAlwaysOnBottomAsync() => app.OnUiAsync(ReadAlwaysOnBottom);

    /// <summary>Requests placement below ordinary windows, or restores ordinary stacking.</summary>
    /// <param name="enabled">Whether to keep this window at the bottom of the window stack.</param>
    /// <returns>Whether the frame accepted the request.</returns>
    /// <remarks>Supported on Windows, macOS and X11 window managers with a below-state hint.</remarks>
    public Task<bool> SetAlwaysOnBottomAsync(bool enabled) => app.OnUiAsync(() => ApplyAlwaysOnBottom(enabled));

    private bool? ReadAlwaysOnBottom() => Native.Windows ? WindowsHost.Find(Id)?.IsAlwaysOnBottom :
        NativeKeepBelow(-1) switch { 1 => false, 2 => true, _ => null };

    private bool ApplyAlwaysOnBottom(bool enabled) =>
        nativeChild is null && (Native.Windows
            ? WindowsHost.Find(Id)?.SetAlwaysOnBottom(enabled) == true
            : NativeKeepBelow(enabled ? 1 : 0) != 0);

    private int NativeKeepBelow(int value)
    {
        if (!OperatingSystem.IsLinux() && !OperatingSystem.IsMacOS()) return 0;
        try { return Native.sp_window_keep_below(Id, value); }
        catch (EntryPointNotFoundException) { return 0; }
    }

    /// <summary>Requests visibility on all desktop workspaces, or restores ordinary workspace placement.</summary>
    /// <param name="visible">Whether the window should appear on all workspaces.</param>
    /// <returns>Whether the native adapter accepted the request. X11 window managers may override it.</returns>
    /// <remarks>Supported on macOS and Linux X11. Windows and native Wayland return false.</remarks>
    public Task<bool> SetVisibleOnAllWorkspacesAsync(bool visible) =>
        app.OnUiAsync(() => ApplyWorkspaceVisibility(visible));

    private bool ApplyWorkspaceVisibility(bool visible) =>
        !OperatingSystem.IsWindows() && Native.sp_extra(Id, Feature.VisibleOnAllWorkspaces, visible ? 1 : 0, "") != 0;

    /// <summary>Requests whether this window appears in the desktop taskbar.</summary>
    /// <param name="visible">Whether the taskbar should include the window.</param>
    /// <returns>Whether the native adapter accepted the request. The desktop shell owns taskbar presentation.</returns>
    /// <remarks>Supported on Windows and by compatible Linux X11 window managers.</remarks>
    public Task<bool> SetTaskbarVisibleAsync(bool visible) =>
        app.OnUiAsync(() => ApplyTaskbarVisibility(visible));

    private bool ApplyTaskbarVisibility(bool visible) => Native.Windows
        ? WindowsWindow.SetTaskbarVisible(Id, visible)
        : OperatingSystem.IsLinux() && Native.sp_extra(Id, Feature.TaskbarVisibility, visible ? 1 : 0, "") != 0;

    /// <summary>Reads whether the open window accepts keyboard and pointer input.</summary>
    /// <returns>The current state, or null if the window or platform does not support this operation.</returns>
    public Task<bool?> GetInputEnabledAsync() => app.OnUiAsync(ReadInputEnabled);

    /// <summary>Changes whether this window accepts keyboard and pointer input.</summary>
    /// <param name="enabled">Whether to accept input.</param>
    /// <returns>Whether the native adapter confirmed the state.</returns>
    public Task<bool> SetInputEnabledAsync(bool enabled) => app.OnUiAsync(() => ApplyInputEnabled(enabled));

    private bool? ReadInputEnabled() => Native.Windows ? WindowsWindow.GetInputEnabled(Id) : NativeInputEnabled(-1);

    private bool ApplyInputEnabled(bool enabled) => Native.Windows
        ? WindowsWindow.SetInputEnabled(Id, enabled)
        : NativeInputEnabled(enabled ? 1 : 0) == enabled;

    private bool? NativeInputEnabled(int value)
    {
        if (!OperatingSystem.IsLinux() && !OperatingSystem.IsMacOS()) return null;
        try
        {
            return Native.sp_window_input_enabled(Id, value) switch
            {
                1 => false,
                2 => true,
                _ => null
            };
        }
        catch (EntryPointNotFoundException) { return null; }
    }

    /// <summary>Reads the window's native capture protection or sharing policy.</summary>
    /// <remarks>On macOS this reports the legacy sharing policy, not whether screen capture is blocked.</remarks>
    /// <returns>The native state, or null if the window or platform cannot report it.</returns>
    public Task<bool?> GetContentProtectedAsync() => app.OnUiAsync(ReadContentProtected);

    /// <summary>Requests a native capture protection or sharing policy for this window.</summary>
    /// <remarks>On macOS the legacy sharing policy is not a reliable way to prevent capture, including by ScreenCaptureKit.</remarks>
    /// <param name="enabled">Whether to request exclusion.</param>
    /// <returns>Whether the native adapter accepted the setting.</returns>
    public Task<bool> SetContentProtectedAsync(bool enabled) => app.OnUiAsync(() => ApplyContentProtected(enabled));

    private bool? ReadContentProtected() => Native.Windows ? WindowsContentProtection.Get(Id)
        : OperatingSystem.IsMacOS() ? Native.MacContentProtectionGet(Id) : null;

    private bool ApplyContentProtected(bool enabled) => Native.Windows ? WindowsContentProtection.Set(Id, enabled)
        : OperatingSystem.IsMacOS() && Native.MacContentProtectionSet(Id, enabled);

    /// <summary>Reads the native minimize-button policy on Windows or macOS.</summary>
    /// <returns>The configured state, or null if the window or platform is unavailable.</returns>
    public Task<bool?> GetMinimizableAsync() => app.OnUiAsync(() => ReadCaptionButton(CaptionButton.Minimize));

    /// <summary>Enables or disables native minimization from the window frame on Windows or macOS.</summary>
    /// <param name="enabled">Whether to allow user-initiated minimization.</param>
    /// <returns>Whether the frame accepted the request.</returns>
    public Task<bool> SetMinimizableAsync(bool enabled) =>
        app.OnUiAsync(() => ApplyCaptionButton(CaptionButton.Minimize, enabled));

    /// <summary>Reads the native maximize-button policy on Windows or macOS.</summary>
    /// <returns>The configured state, or null if the window or platform is unavailable.</returns>
    public Task<bool?> GetMaximizableAsync() => app.OnUiAsync(() => ReadCaptionButton(CaptionButton.Maximize));

    /// <summary>Enables or disables the native maximize button on Windows or the zoom button on macOS.</summary>
    /// <param name="enabled">Whether to allow user-initiated maximization.</param>
    /// <returns>Whether the frame accepted the request.</returns>
    public Task<bool> SetMaximizableAsync(bool enabled) =>
        app.OnUiAsync(() => ApplyCaptionButton(CaptionButton.Maximize, enabled));

    /// <summary>Reads the native close-button policy on Windows, Linux or macOS.</summary>
    /// <returns>The configured state, or null if the window or platform is unavailable.</returns>
    public Task<bool?> GetClosableAsync() => app.OnUiAsync(() => ReadCaptionButton(CaptionButton.Close));

    /// <summary>Changes the native close-button policy on Windows, Linux or macOS.</summary>
    /// <remarks>On Linux, this reports a GTK window-manager hint.</remarks>
    /// <param name="enabled">Whether to allow closing through the frame.</param>
    /// <returns>Whether the frame accepted the request.</returns>
    public Task<bool> SetClosableAsync(bool enabled) =>
        app.OnUiAsync(() => ApplyCaptionButton(CaptionButton.Close, enabled));

    private enum CaptionButton { Minimize, Maximize, Close }

    private bool? ReadCaptionButton(CaptionButton button)
    {
        if (!Native.Windows) return NativeCaptionButton(button, -1);
        if (WindowsHost.Find(Id) is not { } frame) return null;
        return button switch
        {
            CaptionButton.Minimize => frame.IsMinimizable,
            CaptionButton.Maximize => frame.IsMaximizable,
            CaptionButton.Close => frame.IsClosable,
            _ => throw new ArgumentOutOfRangeException(nameof(button))
        };
    }

    private bool ApplyCaptionButton(CaptionButton button, bool enabled)
    {
        if (nativeChild is not null) return false;
        if (!Native.Windows) return NativeCaptionButton(button, enabled ? 1 : 0) == enabled;
        if (WindowsHost.Find(Id) is not { } frame) return false;
        return button switch
        {
            CaptionButton.Minimize => frame.SetMinimizable(enabled),
            CaptionButton.Maximize => frame.SetMaximizable(enabled),
            CaptionButton.Close => frame.SetClosable(enabled),
            _ => throw new ArgumentOutOfRangeException(nameof(button))
        };
    }

    private bool? NativeCaptionButton(CaptionButton button, int value)
    {
        if (!OperatingSystem.IsLinux() && !OperatingSystem.IsMacOS()) return null;
        try
        {
            return Native.sp_caption_button(Id, (int)button, value) switch
            {
                1 => false,
                2 => true,
                _ => null
            };
        }
        catch (EntryPointNotFoundException) { return null; }
    }

    /// <summary>Enables or disables interactive resizing.</summary>
    public void SetResizable(bool enabled) => app.Dispatch(() => Control(WindowControl.Resizable, enabled ? 1 : 0));
    /// <summary>Enters or leaves fullscreen mode.</summary>
    public void SetFullscreen(bool enabled) => app.Dispatch(() => Control(WindowControl.Fullscreen, enabled ? 1 : 0));
    /// <summary>Enters or leaves fullscreen in the current macOS Space.</summary>
    /// <param name="enabled">Whether to enter fullscreen.</param>
    /// <returns>Whether the native frame accepted the request.</returns>
    /// <remarks>Windows and Linux use their ordinary fullscreen mode.</remarks>
    public Task<bool> SetSimpleFullscreenAsync(bool enabled) => app.OnUiAsync(() => ApplySimpleFullscreen(enabled));

    private bool ApplySimpleFullscreen(bool enabled)
    {
        if (nativeChild is not null) return false;
        int value = enabled ? 1 : 0;
        bool accepted;
        if (Native.Windows)
            accepted = WindowsHost.Find(Id)?.Control(WindowControl.Fullscreen, value, 0) == true;
        else if (OperatingSystem.IsLinux())
            accepted = Native.sp_control(Id, WindowControl.Fullscreen, value, 0, "") != 0;
        else if (OperatingSystem.IsMacOS())
        {
            if (enabled && TryInspect(out var info) && info.Fullscreen == 0) TrackPlacement(Snapshot(info));
            try { accepted = Native.sp_window_simple_fullscreen(Id, value) != 0; }
            catch (EntryPointNotFoundException) { return false; }
        }
        else return false;
        if (accepted) QueueStateChange();
        return accepted;
    }

    /// <summary>Requests fullscreen on the display that contains the supplied desktop point.</summary>
    /// <param name="x">Horizontal position in the coordinate system returned by <see cref="GetDisplaysAsync"/>.</param>
    /// <param name="y">Vertical position in the coordinate system returned by <see cref="GetDisplaysAsync"/>.</param>
    /// <returns>Whether the requested display was available and the frame submitted the request.</returns>
    public Task<bool> SetFullscreenOnMonitorAsync(int x, int y) =>
        app.OnUiAsync(() => ApplyFullscreenOnMonitor(x, y));

    private bool ApplyFullscreenOnMonitor(int x, int y)
    {
        if (nativeChild is not null) return false;
        if (Native.Windows) return WindowsHost.Find(Id)?.SetFullscreenOnMonitor(x, y) == true;
        if (!OperatingSystem.IsLinux() && !OperatingSystem.IsMacOS()) return false;
        try { return Native.sp_window_fullscreen_on_monitor(Id, x, y) != 0; }
        catch (EntryPointNotFoundException) { return false; }
    }

    /// <summary>Switches fullscreen mode on or off.</summary>
    public void ToggleFullscreen() => app.Dispatch(() => SetFullscreen(!Inspect().IsFullscreen));

    /// <summary>Sets webview zoom as a percentage from 25 through 500.</summary>
    public void SetZoom(int percent)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(percent, 25);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(percent, 500);
        app.Dispatch(() => Control(WindowControl.Zoom, percent));
    }

    /// <summary>Increases webview zoom by ten percentage points.</summary>
    public void ZoomIn() => app.Dispatch(() => SetZoom(Math.Clamp(Inspect().Zoom + 10, 25, 500)));
    /// <summary>Decreases webview zoom by ten percentage points.</summary>
    public void ZoomOut() => app.Dispatch(() => SetZoom(Math.Clamp(Inspect().Zoom - 10, 25, 500)));
    /// <summary>Restores 100 percent webview zoom.</summary>
    public void ResetZoom() => SetZoom(100);
    /// <summary>Navigates to the preceding history entry if one exists.</summary>
    public void GoBack() => app.Dispatch(() => { if (Inspect().CanGoBack) Control(WindowControl.Back); });
    /// <summary>Navigates to the next history entry if one exists.</summary>
    public void GoForward() => app.Dispatch(() => { if (Inspect().CanGoForward) Control(WindowControl.Forward); });
    /// <summary>Shows the webview print dialog for the current page.</summary>
    public void Print() => app.Dispatch(() => Control(WindowControl.Print));

    /// <summary>Shows a native confirmation dialog. Cancellation returns false.</summary>
    public Task<bool> ConfirmAsync(string title, string message) =>
        app.OnUiAsync(() => Native.Dialog(Id, DialogKind.Confirm, title, message).Length != 0);

    /// <summary>Shows a native desktop message dialog with the requested severity.</summary>
    public Task AlertAsync(string title, string message, DialogMessageKind severity)
    {
        if (!Enum.IsDefined(severity)) throw new ArgumentOutOfRangeException(nameof(severity));
        return app.OnUiAsync(() => Native.MessageWithSeverity(Id, title, message, false, severity));
    }

    /// <summary>Shows a native desktop confirmation with the requested severity. Cancellation returns false.</summary>
    public Task<bool> ConfirmAsync(string title, string message, DialogMessageKind severity)
    {
        if (!Enum.IsDefined(severity)) throw new ArgumentOutOfRangeException(nameof(severity));
        return app.OnUiAsync(() => Native.MessageWithSeverity(Id, title, message, true, severity));
    }
}
