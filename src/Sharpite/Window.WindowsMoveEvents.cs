namespace Sharpite;

/// <summary>Position of a top-level Windows window's outer frame on the desktop.</summary>
/// <param name="X">The horizontal coordinate in physical pixels.</param>
/// <param name="Y">The vertical coordinate in physical pixels.</param>
public readonly record struct WindowsWindowPosition(int X, int Y);

public sealed partial class WindowOptions
{
    internal int WindowsMoveDebounceMilliseconds { get; private set; }

    /// <summary>Sets the quiet period for the managed Windows move event.</summary>
    /// <param name="milliseconds">A delay from 1 to 65535 milliseconds, or zero to deliver every committed move.</param>
    /// <remarks>The event delivers every committed move by default. Calling this method without an argument selects 50 milliseconds.</remarks>
    /// <returns>These options.</returns>
    public WindowOptions DebounceWindowsMoves(int milliseconds = 50)
    {
        if (milliseconds is < 0 or > ushort.MaxValue) throw new ArgumentOutOfRangeException(nameof(milliseconds));
        WindowsMoveDebounceMilliseconds = milliseconds;
        return this;
    }
}

public sealed partial class Window
{
    private WindowsWindowPosition? windowsMovePosition;
    private WindowsMoveDebouncer? windowsMoveDebouncer;
    private int? windowsMoveDelay;
    private bool windowsMovesRetired;

    /// <summary>Occurs on the UI thread after the outer frame of a top-level Windows window moves.</summary>
    /// <remarks>Programmatic and interactive moves are reported. This event is independent of <see cref="StateChanged"/>.</remarks>
    public event Action<WindowsWindowPosition>? WindowsMoved;

    internal void TrackWindowsMove(WindowsWindowPosition? position)
    {
        if (windowsMovesRetired) return;
        if (position is not { } moved)
        {
            windowsMoveDebouncer?.Continue();
            return;
        }

        if (windowsMovePosition == moved) return;
        var delay = windowsMoveDelay ??= Options.WindowsMoveDebounceMilliseconds;
        bool firstPosition = windowsMovePosition is null;
        windowsMovePosition = moved;
        if (firstPosition || WindowsMoved is null) return;

        if (delay == 0) app.Post(() => RaiseWindowsMoved(moved));
        else
        {
            windowsMoveDebouncer ??= new(TimeProvider.System, TimeSpan.FromMilliseconds(delay), app.Post, RaiseWindowsMoved);
            windowsMoveDebouncer.Move(moved);
        }
    }

    internal void RetireWindowsMoveEvents()
    {
        windowsMovesRetired = true;
        windowsMoveDebouncer?.Dispose();
        windowsMoveDebouncer = null;
    }

    private void RaiseWindowsMoved(WindowsWindowPosition position)
    {
        if (!windowsMovesRetired) WindowsMoved?.Invoke(position);
    }
}

public sealed partial class SharpiteApp
{
    internal static void WindowsPositionChanged(int id, WindowsWindowPosition? position)
    {
        if (current is { quitting: false } app && app.windows.TryGetValue(id, out var window))
            window.TrackWindowsMove(position);
    }
}

// Movement and delivery are both serialized on the UI dispatcher. The timer
// only posts, so a queued callback rechecks the most recent deadline on UI.
internal sealed class WindowsMoveDebouncer(TimeProvider clock, TimeSpan delay, Action<Action> post,
    Action<WindowsWindowPosition> deliver) : IDisposable
{
    private ITimer? timer;
    private WindowsWindowPosition? pending;
    private long lastMove;
    private bool retired;

    internal void Move(WindowsWindowPosition position)
    {
        if (retired) return;
        pending = position;
        Continue();
    }

    internal void Continue()
    {
        if (pending is null) return;
        lastMove = clock.GetTimestamp();
        timer ??= clock.CreateTimer(_ => post(Deliver), null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        timer.Change(delay, Timeout.InfiniteTimeSpan);
    }

    private void Deliver()
    {
        if (pending is not { } position) return;
        var remaining = delay - clock.GetElapsedTime(lastMove);
        if (remaining > TimeSpan.Zero)
        {
            timer!.Change(remaining, Timeout.InfiniteTimeSpan);
            return;
        }
        pending = null;
        deliver(position);
    }

    public void Dispose()
    {
        retired = true;
        pending = null;
        timer?.Dispose();
        timer = null;
    }
}
