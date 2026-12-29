namespace Sharpite;

// Movement and delivery are both serialized on the UI dispatcher. The timer
// only posts, so a queued callback rechecks the most recent deadline on UI.
internal sealed class WindowMoveDebouncer<TPosition>(TimeProvider clock, TimeSpan delay, Action<Action> post,
    Action<TPosition> deliver) : IDisposable where TPosition : struct
{
    private ITimer? timer;
    private TPosition? pending;
    private long lastMove;
    private bool retired;

    internal void Move(TPosition position)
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
