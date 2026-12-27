using Xunit;

namespace Sharpite.Tests;

/// <summary>Checks completion and lifecycle of full WebView2 profile clearing.</summary>
public sealed class WebViewDataTests
{
    /// <summary>The request completes only after its matching native callback.</summary>
    [Fact]
    public async Task ClearAllWaitsForItsOwnCompletion()
    {
        long first = 0, second = 0;
        var a = Native.AwaitClearAll(id => { first = id; return true; }, CancellationToken.None);
        var b = Native.AwaitClearAll(id => { second = id; return true; }, CancellationToken.None);
        Native.CompleteClearAll(first, 0);
        await a;
        Assert.False(b.IsCompleted);
        Native.CompleteClearAll(second, unchecked((int)0x80004005));
        await Assert.ThrowsAnyAsync<Exception>(() => b);
        Native.CompleteClearAll(first, 0);
    }

    /// <summary>Shutdown releases pending requests, and a late callback is harmless.</summary>
    [Fact]
    public async Task ClearAllStopsWaitingOnShutdown()
    {
        using var stop = new CancellationTokenSource();
        long ticket = 0;
        var request = Native.AwaitClearAll(id => { ticket = id; return true; }, stop.Token);
        stop.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => request);
        Native.CompleteClearAll(ticket, 0);
        await Assert.ThrowsAsync<PlatformNotSupportedException>(() => Native.AwaitClearAll(_ => false, CancellationToken.None));
    }

    /// <summary>A request already cancelled by shutdown is never submitted.</summary>
    [Fact]
    public async Task ClearAllDoesNotStartAfterShutdown()
    {
        using var stop = new CancellationTokenSource();
        stop.Cancel();
        var started = false;
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Native.AwaitClearAll(_ => { started = true; return true; }, stop.Token));
        Assert.False(started);
    }
}
