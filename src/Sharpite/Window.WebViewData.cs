using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Sharpite;

public sealed partial class SharpiteApp
{
    internal CancellationToken StoppedToken => stopped.Token;
}

public sealed partial class Window
{
    /// <summary>Clears all browsing data in this window's WebView2 profile.</summary>
    /// <remarks>Windows WebView2 only. Other windows sharing the profile are affected. The task completes when WebView2 reports completion. Closing the window or stopping the app cancels the wait; if no callback arrives within two minutes, the wait times out. Neither condition cancels a submitted clearing operation.</remarks>
    /// <returns>A task completed after WebView2 finishes clearing the profile.</returns>
    public async Task ClearAllWebViewDataAsync()
    {
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(app.StoppedToken);
        void OnClosed()
        {
            try { lifetime.Cancel(); }
            catch (ObjectDisposedException) { }
        }
        var completion = await app.OnUiAsync(() =>
        {
            if (!Native.Windows || app.Backend != WebViewBackend.System)
                throw new PlatformNotSupportedException("Clearing all profile data requires Windows WebView2.");
            Closed += OnClosed;
            return Native.ClearAllWebViewData(Id, lifetime.Token);
        }).ConfigureAwait(false);
        try { await completion.ConfigureAwait(false); }
        finally { Closed -= OnClosed; }
    }
}

internal static partial class Native
{
    private static long nextClearTicket;
    private static readonly ConcurrentDictionary<long, TaskCompletionSource<int>> pendingClears = new();

    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    [LibraryImport(Library)]
    private static unsafe partial int sp_webview_clear_all(int id, long ticket, delegate* unmanaged[Cdecl]<long, int, void> callback);

    private static unsafe int StartClearAll(int id, long ticket) => sp_webview_clear_all(id, ticket, &OnWebViewDataCleared);

    internal static Task ClearAllWebViewData(int id, CancellationToken stopped) =>
        AwaitClearAll(ticket => StartClearAll(id, ticket) != 0, stopped);

    internal static async Task AwaitClearAll(Func<long, bool> start, CancellationToken stopped)
    {
        var ticket = Interlocked.Increment(ref nextClearTicket);
        var completion = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!pendingClears.TryAdd(ticket, completion)) throw new InvalidOperationException("Duplicate webview request.");
        try
        {
            stopped.ThrowIfCancellationRequested();
            bool started;
            try { started = start(ticket); }
            catch (EntryPointNotFoundException ex)
            {
                throw new PlatformNotSupportedException("The native adapter does not support full profile clearing.", ex);
            }
            if (!started) throw new PlatformNotSupportedException("WebView2 could not start clearing profile data.");
            var result = await completion.Task.WaitAsync(TimeSpan.FromMinutes(2), stopped).ConfigureAwait(false);
            Marshal.ThrowExceptionForHR(result);
        }
        finally { pendingClears.TryRemove(ticket, out _); }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void OnWebViewDataCleared(long ticket, int result)
    {
        CompleteClearAll(ticket, result);
    }

    internal static void CompleteClearAll(long ticket, int result)
    {
        if (pendingClears.TryGetValue(ticket, out var completion)) completion.TrySetResult(result);
    }
}
