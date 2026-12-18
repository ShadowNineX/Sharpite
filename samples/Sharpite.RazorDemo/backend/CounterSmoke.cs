namespace Sharpite.RazorDemo;

// A cold webview can take longer to start than the entire counter interaction.
// A queued startup callback must never expire a later phase or overwrite a pass.
internal sealed class CounterSmoke : IDisposable
{
    private enum Stage { LoadingPage, RenderingCounter, WaitingForClick, UpdatingCount, Finished }

    private readonly Lock gate = new();
    private readonly TimeProvider clock;
    private readonly Action<string?> finish;
    private ITimer timer;
    private Stage stage;

    internal CounterSmoke(TimeProvider clock, Action<string?> finish)
    {
        this.clock = clock;
        this.finish = finish;
        timer = Deadline(startup: true, seconds: 30);
    }

    internal void PageLoaded()
    {
        lock (gate)
        {
            if (stage == Stage.LoadingPage) stage = Stage.RenderingCounter;
        }
    }

    internal bool BeginClick()
    {
        lock (gate)
        {
            // A component can render before the browser reports navigation complete.
            if (stage is not (Stage.LoadingPage or Stage.RenderingCounter)) return false;
            stage = Stage.WaitingForClick;
            timer.Dispose();
            timer = Deadline(startup: false, seconds: 15);
            return true;
        }
    }

    internal void Clicked()
    {
        lock (gate)
        {
            if (stage == Stage.WaitingForClick) stage = Stage.UpdatingCount;
        }
    }

    internal void Rendered(string? count)
    {
        lock (gate)
        {
            if (stage == Stage.UpdatingCount)
                End(count == "Count: 1" ? null : "The DOM did not show Count: 1 after the click.");
        }
    }

    internal void Fail(string message)
    {
        lock (gate) End(message);
    }

    private ITimer Deadline(bool startup, int seconds) => clock.CreateTimer(_ =>
    {
        lock (gate)
        {
            if (stage == Stage.Finished || startup != (stage is Stage.LoadingPage or Stage.RenderingCounter)) return;
            var step = stage switch
            {
                Stage.LoadingPage => "the webview to load the page",
                Stage.RenderingCounter => "the first Razor render",
                Stage.WaitingForClick => "the DOM click to reach C#",
                _ => "the updated count to appear in the DOM"
            };
            End($"Timed out after {seconds} seconds waiting for {step}.");
        }
    }, null, TimeSpan.FromSeconds(seconds), Timeout.InfiniteTimeSpan);

    private void End(string? error)
    {
        if (stage == Stage.Finished) return;
        stage = Stage.Finished;
        timer.Dispose();
        finish(error);
    }

    public void Dispose()
    {
        lock (gate)
        {
            stage = Stage.Finished;
            timer.Dispose();
        }
    }
}
