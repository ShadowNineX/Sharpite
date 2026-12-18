using Sharpite.Samples;
using Xunit;

namespace Sharpite.Tests;

/// <summary>Exercises the shared browser deadlines without sleeping or launching a UI.</summary>
public sealed class SmokeTestTests
{
    /// <summary>Only the first frontend signal starts the interaction, even across navigations and child windows.</summary>
    [Theory]
    [InlineData(15)]
    [InlineData(20)]
    [InlineData(30)]
    public void RepeatedReadinessDoesNotRestartTheClock(int seconds)
    {
        var clock = new SmokeClock();
        var results = new List<string?>();
        using var smoke = new SmokeTest(clock, seconds, results.Add);
        Assert.True(smoke.Begin("the main page"));
        Assert.True(smoke.WaitingFor("the child window"));
        smoke.PageLoaded("another page");
        Assert.False(smoke.Begin("the preview"));
        Assert.Equal([TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(seconds)], clock.Durations);

        clock.Fire(0);
        Assert.Empty(results);
        clock.Fire(1);
        smoke.Pass();
        Assert.Contains("the child window", Assert.Single(results));
    }

    /// <summary>The process cannot succeed if the browser skipped initialization.</summary>
    [Fact]
    public void RejectsCompletionBeforeReadiness()
    {
        var results = new List<string?>();
        using var smoke = new SmokeTest(new SmokeClock(), 20, results.Add);
        smoke.Pass();
        Assert.False(smoke.Begin("a late launch"));
        Assert.Contains("before the page was ready", Assert.Single(results));
    }

    /// <summary>When a page fails, a late result and both timers leave the original diagnostic intact.</summary>
    [Fact]
    public void FrontendFailureIsTerminal()
    {
        var clock = new SmokeClock();
        var results = new List<string?>();
        using var smoke = new SmokeTest(clock, 30, results.Add);
        Assert.True(smoke.Begin("a click"));
        smoke.Fail("missing button");
        smoke.Pass();
        clock.Fire(0);
        clock.Fire(1);
        Assert.Equal("missing button", Assert.Single(results));
    }

    /// <summary>Disposing a closing app silences all outstanding callbacks.</summary>
    [Fact]
    public void DisposingDuringInteractionPreventsCallbacks()
    {
        var clock = new SmokeClock();
        var results = new List<string?>();
        using var smoke = new SmokeTest(clock, 15, results.Add);
        Assert.True(smoke.Begin("a greeting"));
        smoke.Dispose();
        clock.Fire(0);
        clock.Fire(1);
        smoke.Pass();
        smoke.Fail("late error");
        Assert.Empty(results);
    }
}

internal sealed class SmokeClock : TimeProvider
{
    private readonly List<Action> callbacks = [];
    internal List<TimeSpan> Durations { get; } = [];

    // A callback already queued on a worker may execute after disposal.
    internal void Fire(int index) => callbacks[index]();

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
    {
        Assert.Equal(Timeout.InfiniteTimeSpan, period);
        Durations.Add(dueTime);
        callbacks.Add(() => callback(state));
        return System.CreateTimer(callback, state, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
    }
}
