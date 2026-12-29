using Xunit;

namespace Sharpite.Tests;

/// <summary>Exercises the Windows move delivery policy without a native window.</summary>
public sealed class WindowsMoveDebouncerTests
{
    /// <summary>The optional policy accepts the full range of supported durations.</summary>
    [Fact]
    public void AllowsImmediateOrBoundedDebounce()
    {
        var options = new WindowOptions("probe");
        Assert.Equal(0, options.WindowsMoveDebounceMilliseconds);
        Assert.Same(options, options.DebounceWindowsMoves());
        Assert.Equal(50, options.WindowsMoveDebounceMilliseconds);
        Assert.Equal(1, options.DebounceWindowsMoves(1).WindowsMoveDebounceMilliseconds);
        Assert.Equal(65535, options.DebounceWindowsMoves(65535).WindowsMoveDebounceMilliseconds);
        Assert.Equal(0, options.DebounceWindowsMoves(0).WindowsMoveDebounceMilliseconds);
        Assert.Throws<ArgumentOutOfRangeException>(() => options.DebounceWindowsMoves(-1));
        Assert.Throws<ArgumentOutOfRangeException>(() => options.DebounceWindowsMoves(65536));
    }

    /// <summary>Only the last committed point is published after movement becomes quiet.</summary>
    [Fact]
    public void TrailingDeliveryKeepsLastCommittedPosition()
    {
        var clock = new MoveClock();
        var dispatch = new Queue<Action>();
        var seen = new List<WindowsWindowPosition>();
        using var debounce = new WindowMoveDebouncer<WindowsWindowPosition>(clock, TimeSpan.FromMilliseconds(50), dispatch.Enqueue, seen.Add);
        debounce.Continue();
        Assert.Empty(clock.Timers);
        debounce.Move(new(-40, 20));
        clock.Advance(40);
        debounce.Move(new(-12, 72));
        clock.Advance(40);
        debounce.Continue();
        clock.Advance(49);
        Assert.Empty(dispatch);
        clock.Advance(1);
        Assert.Single(dispatch);
        dispatch.Dequeue()();
        Assert.Equal(new WindowsWindowPosition(-12, 72), Assert.Single(seen));
        clock.Advance(100);
        Assert.Empty(dispatch);
        Assert.Single(seen);
        Assert.Single(clock.Timers);
    }

    /// <summary>A queued stale callback cannot publish after another move or after teardown.</summary>
    [Fact]
    public void QueuedCallbacksRecheckMoveTimeAndRetirement()
    {
        var clock = new MoveClock();
        var dispatch = new Queue<Action>();
        var seen = new List<WindowsWindowPosition>();
        var debounce = new WindowMoveDebouncer<WindowsWindowPosition>(clock, TimeSpan.FromMilliseconds(50), dispatch.Enqueue, seen.Add);
        debounce.Move(new(10, 20));
        clock.Advance(50);
        debounce.Move(new(30, 40));
        dispatch.Dequeue()();
        Assert.Empty(seen);
        clock.Advance(49);
        Assert.Empty(dispatch);
        clock.Advance(1);
        debounce.Dispose();
        dispatch.Dequeue()();
        debounce.Move(new(300, 400));
        clock.Advance(100);
        Assert.Empty(seen);
        Assert.Empty(dispatch);
        Assert.True(Assert.Single(clock.Timers).IsDisposed);
    }

    /// <summary>Movement in one window cannot extend a peer window's delay.</summary>
    [Fact]
    public void WindowsKeepIndependentDeadlines()
    {
        var clock = new MoveClock();
        var dispatch = new Queue<Action>();
        var seen = new List<WindowsWindowPosition>();
        using var first = new WindowMoveDebouncer<WindowsWindowPosition>(clock, TimeSpan.FromMilliseconds(50), dispatch.Enqueue, seen.Add);
        using var second = new WindowMoveDebouncer<WindowsWindowPosition>(clock, TimeSpan.FromMilliseconds(50), dispatch.Enqueue, seen.Add);
        first.Move(new(10, 20));
        second.Move(new(30, 40));
        clock.Advance(40);
        first.Move(new(50, 60));
        clock.Advance(10);
        dispatch.Dequeue()();
        Assert.Equal(new WindowsWindowPosition(30, 40), Assert.Single(seen));
        clock.Advance(40);
        dispatch.Dequeue()();
        Assert.Equal([new(30, 40), new(50, 60)], seen);
    }

    /// <summary>Linux uses the same trailing timing with a separate option and native coordinate type.</summary>
    [Fact]
    public void LinuxX11MovesUseTheirOwnOptionAndLogicalCoordinates()
    {
        var options = new WindowOptions("probe").DebounceWindowsMoves(7);
        Assert.Equal(0, options.LinuxX11MoveDebounceMilliseconds);
        Assert.Throws<ArgumentOutOfRangeException>(() => options.DebounceLinuxX11Moves(-1));
        Assert.Throws<ArgumentOutOfRangeException>(() => options.DebounceLinuxX11Moves(65536));
        Assert.Equal(65535, options.DebounceLinuxX11Moves(65535).LinuxX11MoveDebounceMilliseconds);
        Assert.Equal(0, options.DebounceLinuxX11Moves(0).LinuxX11MoveDebounceMilliseconds);
        Assert.Equal(50, options.DebounceLinuxX11Moves().LinuxX11MoveDebounceMilliseconds);
        Assert.Equal(7, options.WindowsMoveDebounceMilliseconds);

        var clock = new MoveClock();
        var dispatch = new Queue<Action>();
        var seen = new List<LinuxX11WindowPosition>();
        using var move = new WindowMoveDebouncer<LinuxX11WindowPosition>(clock,
            TimeSpan.FromMilliseconds(options.LinuxX11MoveDebounceMilliseconds), dispatch.Enqueue, seen.Add);
        move.Move(new(-40, 20));
        clock.Advance(49);
        move.Move(new(-12, 72));
        clock.Advance(49);
        Assert.Empty(dispatch);
        clock.Advance(1);
        dispatch.Dequeue()();
        Assert.Equal(new LinuxX11WindowPosition(-12, 72), Assert.Single(seen));
    }

    private sealed class MoveClock : TimeProvider
    {
        internal readonly List<MoveTimer> Timers = [];
        private long ticks;

        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => ticks;

        internal void Advance(int milliseconds)
        {
            ticks += TimeSpan.FromMilliseconds(milliseconds).Ticks;
            foreach (var timer in Timers) timer.FireIfDue();
        }

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = new MoveTimer(this, () => callback(state));
            timer.Change(dueTime, period);
            Timers.Add(timer);
            return timer;
        }
    }

    private sealed class MoveTimer(MoveClock clock, Action callback) : ITimer
    {
        private long? due;
        internal bool IsDisposed { get; private set; }

        public bool Change(TimeSpan dueTime, TimeSpan period)
        {
            Assert.Equal(Timeout.InfiniteTimeSpan, period);
            Assert.False(IsDisposed);
            due = dueTime == Timeout.InfiniteTimeSpan ? null : clock.GetTimestamp() + dueTime.Ticks;
            return true;
        }

        internal void FireIfDue()
        {
            if (due is not { } target || target > clock.GetTimestamp()) return;
            due = null;
            callback();
        }

        public void Dispose()
        {
            IsDisposed = true;
            due = null;
        }

        public ValueTask DisposeAsync()
        {
            Dispose();
            return ValueTask.CompletedTask;
        }
    }
}
