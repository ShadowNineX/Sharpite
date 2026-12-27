using Xunit;

namespace Sharpite.Tests;

/// <summary>Checks application quit vetoes and shutdown callback ordering.</summary>
public sealed class ApplicationLifecycleTests
{
    /// <summary>An ordinary quit runs the veto and shutdown callbacks in order.</summary>
    [Fact]
    public void OrdinaryQuitRunsCallbacksOnce()
    {
        var events = new List<string>();
        using var app = SharpiteApp.CreateBuilder()
            .ShouldQuit(() => { events.Add("should"); return true; })
            .OnShutdown(() => events.Add("shutdown"))
            .PostShutdown(() => events.Add("post"))
            .Build();

        Assert.True(app.AcceptQuit(forced: false));
        Assert.Equal(["should", "shutdown"], events);
        Assert.True(app.QuitApproved);
        Assert.False(app.QuitInProgress);

        app.Dispose();
        Assert.Equal(["should", "shutdown", "post"], events);
        Assert.False(app.AcceptQuit(forced: false));
        Assert.Equal(1, events.Count(value => value == "should"));
    }

    /// <summary>A veto leaves the app retryable and does not run cleanup callbacks.</summary>
    [Fact]
    public void QuitVetoCanBeRetried()
    {
        var allow = false;
        var shutdowns = 0;
        using var app = SharpiteApp.CreateBuilder()
            .ShouldQuit(() => allow)
            .OnShutdown(() => shutdowns++)
            .Build();

        Assert.False(app.AcceptQuit(forced: false));
        Assert.Equal(0, shutdowns);

        allow = true;
        Assert.True(app.AcceptQuit(forced: false));
        Assert.Equal(1, shutdowns);
    }

    /// <summary>Forced teardown bypasses application vetoes but still runs one-time shutdown callbacks.</summary>
    [Fact]
    public void ForcedQuitBypassesVeto()
    {
        var vetoCalls = 0;
        var shutdowns = 0;
        using var app = SharpiteApp.CreateBuilder()
            .ShouldQuit(() => { vetoCalls++; return false; })
            .OnShutdown(() => shutdowns++)
            .Build();

        Assert.True(app.AcceptQuit(forced: true));
        Assert.Equal(0, vetoCalls);
        Assert.Equal(1, shutdowns);
    }
}
