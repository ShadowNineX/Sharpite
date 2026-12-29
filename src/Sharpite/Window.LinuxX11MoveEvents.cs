namespace Sharpite;

/// <summary>Position reported by GTK for an X11 window.</summary>
/// <param name="X">The horizontal coordinate in logical desktop units.</param>
/// <param name="Y">The vertical coordinate in logical desktop units.</param>
public readonly record struct LinuxX11WindowPosition(int X, int Y);

public sealed partial class WindowOptions
{
    internal int LinuxX11MoveDebounceMilliseconds { get; private set; }

    /// <summary>Sets the quiet period for managed GTK 3 window move events on X11 and XWayland.</summary>
    /// <param name="milliseconds">A delay from 1 to 65535 milliseconds, or zero to deliver each observed position.</param>
    /// <remarks>There is no timer by default. Calling this method without an argument selects 50 milliseconds.</remarks>
    /// <returns>These options.</returns>
    public WindowOptions DebounceLinuxX11Moves(int milliseconds = 50)
    {
        if (milliseconds is < 0 or > ushort.MaxValue) throw new ArgumentOutOfRangeException(nameof(milliseconds));
        LinuxX11MoveDebounceMilliseconds = milliseconds;
        return this;
    }
}

public sealed partial class Window
{
    internal const string LinuxX11ConfigureNotification = "gtk3-x11-configure";
    private LinuxX11WindowPosition? linuxX11MovePosition;
    private WindowMoveDebouncer<LinuxX11WindowPosition>? linuxX11MoveDebouncer;
    private int? linuxX11MoveDelay;
    private bool linuxX11MoveQueued;
    private bool linuxX11MovesRetired;

    /// <summary>Occurs on the UI thread after GTK 3 observes a different window position on X11 or XWayland.</summary>
    /// <remarks>The coordinates use the same GTK window gravity as <see cref="WindowState"/>. Native Wayland has no global window position.</remarks>
    public event Action<LinuxX11WindowPosition>? LinuxX11Moved;

    internal void QueueLinuxX11Move()
    {
        if (linuxX11MoveQueued || linuxX11MovesRetired) return;
        linuxX11MoveQueued = true;
        // The native configure handler runs before GTK applies the event.
        app.Post(ObserveLinuxX11Position);
    }

    private void ObserveLinuxX11Position()
    {
        linuxX11MoveQueued = false;
        if (linuxX11MovesRetired || !TryInspect(out var observed)) return;
        var position = new LinuxX11WindowPosition(observed.X, observed.Y);
        if (linuxX11MovePosition == position) return;
        var delay = linuxX11MoveDelay ??= Options.LinuxX11MoveDebounceMilliseconds;
        bool firstPosition = linuxX11MovePosition is null;
        linuxX11MovePosition = position;
        if (firstPosition || LinuxX11Moved is null) return;

        if (delay == 0) RaiseLinuxX11Moved(position);
        else
        {
            linuxX11MoveDebouncer ??= new(TimeProvider.System, TimeSpan.FromMilliseconds(delay), app.Post, RaiseLinuxX11Moved);
            linuxX11MoveDebouncer.Move(position);
        }
    }

    internal void RetireLinuxX11MoveEvents()
    {
        linuxX11MovesRetired = true;
        linuxX11MoveDebouncer?.Dispose();
        linuxX11MoveDebouncer = null;
    }

    private void RaiseLinuxX11Moved(LinuxX11WindowPosition position)
    {
        if (!linuxX11MovesRetired) LinuxX11Moved?.Invoke(position);
    }
}
