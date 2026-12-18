using Microsoft.Extensions.DependencyInjection;

namespace Sharpite.Samples;

// One startup deadline per process. Navigating back, opening a second window
// or calling the readiness binding again must never extend the interaction.
internal sealed class SmokeTest : IDisposable
{
    private readonly Lock gate = new();
    private readonly TimeProvider clock;
    private readonly int interactionSeconds;
    private readonly Action<string?> finish;
    private ITimer? timer;
    private bool started;
    private string step = "the webview to load the page";

    internal SmokeTest(TimeProvider clock, int interactionSeconds, Action<string?> finish)
    {
        this.clock = clock;
        this.interactionSeconds = interactionSeconds;
        this.finish = finish;
        timer = Deadline(false, 30);
    }

    internal bool Begin(string waitingFor)
    {
        lock (gate)
        {
            if (started || timer is null) return false;
            started = true;
            step = waitingFor;
            timer.Dispose();
            timer = Deadline(true, interactionSeconds);
            return true;
        }
    }

    internal void PageLoaded(string waitingFor)
    {
        lock (gate)
        {
            if (!started) step = waitingFor;
        }
    }

    internal bool WaitingFor(string waitingFor)
    {
        lock (gate)
        {
            if (!started || timer is null) return false;
            step = waitingFor;
            return true;
        }
    }

    internal void Pass()
    {
        lock (gate) End(started ? null : "Received a result before the page was ready.");
    }

    internal void Fail(string message)
    {
        lock (gate) End(message);
    }

    private ITimer Deadline(bool interaction, int seconds) => clock.CreateTimer(_ =>
    {
        lock (gate)
        {
            // A callback queued before Dispose can run during the next phase.
            if (started == interaction) End($"Timed out after {seconds} seconds waiting for {step}.");
        }
    }, null, TimeSpan.FromSeconds(seconds), Timeout.InfiniteTimeSpan);

    private void End(string? error)
    {
        if (timer is null) return;
        timer.Dispose();
        timer = null;
        finish(error);
    }

    public void Dispose()
    {
        lock (gate)
        {
            timer?.Dispose();
            timer = null;
        }
    }

    internal static void Run(SharpiteBuilder builder, string[] args, int seconds, string success)
    {
        if (args.Contains("--smoke"))
        {
            Environment.ExitCode = 1;
            builder.CaptureFrontendErrors();
            builder.Services.AddSingleton(sp => Watch(sp.GetRequiredService<SharpiteApp>(), seconds, success));
        }
        using var desktop = builder.Build();
        _ = desktop.Services.GetService<SmokeTest>();
        desktop.Run();
    }

    private static SmokeTest Watch(SharpiteApp app, int seconds, string success)
    {
        var smoke = new SmokeTest(TimeProvider.System, seconds, error =>
        {
            if (error is null)
            {
                Console.WriteLine($"PASS: {success}");
                Environment.ExitCode = 0;
            }
            else Console.Error.WriteLine($"Smoke test failed ({app.Backend}): {error}");
            app.Quit();
        });
        app.WindowReady += window =>
        {
            if (window.Name == "main") smoke.PageLoaded("the frontend to start");
        };
        app.Error += error =>
        {
            // The demos deliberately exercise rejected navigations.
            if (error.Source is "frontend" or "callback" or "native" or "webview" or "chromium")
                smoke.Fail($"{error.Source}: {error.Message}");
        };
        return smoke;
    }
}
