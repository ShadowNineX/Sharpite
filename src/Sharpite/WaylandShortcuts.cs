namespace Sharpite;

public sealed partial class SharpiteApp
{
    private sealed class PortalShortcutBatch(Document? owner)
    {
        internal Document? Owner { get; } = owner;
        internal Dictionary<int, Shortcut> Entries { get; } = [];
        internal int RequestedIndex { get; set; }
        internal TaskCompletionSource<bool>? Response { get; set; }
        internal bool Revoked { get; set; }
    }

    private readonly SemaphoreSlim portalShortcutGate = new(1);
    private PortalShortcutBatch? portalShortcutBatch;
    private bool usesHotkeyPortal;

    private async Task RegisterStartupPortalShortcutsAsync()
    {
        try
        {
            if (builder.Shortcuts.Count > MaxShortcuts) throw new InvalidOperationException("Too many active shortcuts.");
            var planned = builder.Shortcuts.Select(pair =>
                CreateShortcut(pair.Key, pair.Value.Pressed, pair.Value.Released, null)).ToArray();
            await RegisterPortalShortcutsAsync(planned, null, default).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (quitting || stopped.IsCancellationRequested) { }
        catch (Exception ex) { Post(() => Report(new("shortcuts", ex.Message, Exception: ex))); }
    }

    private async Task RegisterPortalShortcutsAsync(Shortcut[] planned, Document? owner, CancellationToken token)
    {
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(token, stopped.Token);
        var cancellation = lifetime.Token;
        await portalShortcutGate.WaitAsync(cancellation).ConfigureAwait(false);
        var batch = new PortalShortcutBatch(owner);
        bool committed = false;
        try
        {
            await DispatchAsync(() =>
            {
                cancellation.ThrowIfCancellationRequested();
                ValidateShortcuts(planned);
                portalShortcutBatch = batch;
            }).ConfigureAwait(false);

            foreach (var shortcut in planned)
            {
                var response = await OnUiAsync(() =>
                {
                    CheckPendingBatch();
                    var index = NextShortcutIndex();
                    var completion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                    batch.Entries.Add(index, shortcut);
                    batch.RequestedIndex = index;
                    batch.Response = completion;
                    if (Native.sp_hotkey(index, shortcut.Key.Modifiers, shortcut.Key.Key) != 2)
                        throw PortalUnavailable();
                    return completion.Task;
                }).ConfigureAwait(false);
                if (!await response.WaitAsync(cancellation).ConfigureAwait(false)) throw PortalUnavailable();
            }

            await DispatchAsync(() =>
            {
                CheckPendingBatch();
                foreach (var (index, shortcut) in batch.Entries) shortcuts.Add(index, shortcut);
                portalShortcutBatch = null;
            }).ConfigureAwait(false);
            committed = true;
        }
        finally
        {
            try
            {
                if (!committed && running && !quitting)
                    await DispatchAsync(() =>
                    {
                        if (portalShortcutBatch == batch) CancelPortalShortcuts(batch);
                    }).ConfigureAwait(false);
            }
            catch (Exception ex) when ((quitting || !running) && ex is OperationCanceledException or InvalidOperationException) { }
            finally { portalShortcutGate.Release(); }
        }

        void CheckPendingBatch()
        {
            cancellation.ThrowIfCancellationRequested();
            if (portalShortcutBatch != batch) throw new OperationCanceledException();
            if (batch.Revoked) throw PortalUnavailable();
        }
    }

    private void ReceivePortalShortcut(int kind, int index, string status)
    {
        if (kind == 27) shortcuts.Remove(index);
        if (portalShortcutBatch is not { } batch) return;

        if (kind == 27 && batch.Entries.ContainsKey(index))
        {
            batch.Revoked = true;
            batch.Response?.TrySetResult(false);
        }
        if (kind == 26 && batch.RequestedIndex == index)
            batch.Response?.TrySetResult(status == "bound");
    }

    private void CancelPortalShortcuts(PortalShortcutBatch batch)
    {
        portalShortcutBatch = null;
        foreach (var index in batch.Entries.Keys) Native.sp_hotkey(index, 0, null);
        batch.Response?.TrySetCanceled();
    }

    private static PlatformNotSupportedException PortalUnavailable() =>
        new("The Wayland desktop portal could not bind the requested global shortcuts.");
}
