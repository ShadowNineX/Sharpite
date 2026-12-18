using Sharpite.RazorDemo;
using Xunit;

namespace Sharpite.Tests;

/// <summary>Checks the Razor smoke deadlines without opening a browser or sleeping.</summary>
public sealed class CounterSmokeTests
{
    /// <summary>A late startup timeout cannot fail a rendered page or an already completed interaction.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void FirstRenderStartsAFreshInteractionDeadline(bool navigationFirst)
    {
        var clock = new Deadlines();
        var results = new List<string?>();
        using var smoke = new CounterSmoke(clock, results.Add);
        if (navigationFirst) smoke.PageLoaded();
        Assert.True(smoke.BeginClick());
        if (!navigationFirst) smoke.PageLoaded();
        Assert.False(smoke.BeginClick());
        Assert.Equal([TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(15)], clock.Durations);

        clock.Fire(0);
        smoke.Rendered("Count: 1");
        Assert.Empty(results);
        smoke.Clicked();
        smoke.Rendered("Count: 1");
        clock.Fire(1);
        Assert.Null(Assert.Single(results));
    }

    /// <summary>Timeouts identify the last missing browser or Razor event and cannot turn into a pass.</summary>
    [Theory]
    [InlineData(false, false, false, "webview to load")]
    [InlineData(true, false, false, "first Razor render")]
    [InlineData(true, true, false, "DOM click")]
    [InlineData(true, true, true, "updated count")]
    public void ReportsStalledStep(bool loaded, bool rendered, bool clicked, string expected)
    {
        var clock = new Deadlines();
        var results = new List<string?>();
        using var smoke = new CounterSmoke(clock, results.Add);
        if (loaded) smoke.PageLoaded();
        if (rendered) Assert.True(smoke.BeginClick());
        if (clicked) smoke.Clicked();
        clock.Fire(rendered ? 1 : 0);
        Assert.False(smoke.BeginClick());
        smoke.Clicked();
        smoke.Rendered("Count: 1");
        Assert.Contains(expected, Assert.Single(results));
    }

    /// <summary>A C# increment alone cannot pass the smoke test when the screen is stale.</summary>
    [Fact]
    public void RequiresUpdatedDom()
    {
        var results = new List<string?>();
        using var smoke = new CounterSmoke(new Deadlines(), results.Add);
        Assert.True(smoke.BeginClick());
        smoke.Clicked();
        smoke.Rendered("Count: 0");
        Assert.Contains("DOM", Assert.Single(results));
    }

    /// <summary>The first failure wins even when the browser reports an error while shutting down.</summary>
    [Fact]
    public void KeepsOriginalError()
    {
        var clock = new Deadlines();
        var results = new List<string?>();
        using var smoke = new CounterSmoke(clock, results.Add);
        smoke.Fail("navigation failed");
        smoke.Fail("cancelled");
        clock.Fire(0);
        Assert.Equal("navigation failed", Assert.Single(results));
    }

    private sealed class Deadlines : TimeProvider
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
}
