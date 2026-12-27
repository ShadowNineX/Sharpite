namespace Sharpite;

public sealed partial class SharpiteBuilder
{
    private readonly List<Func<bool>> quitPredicates = [];
    private readonly List<Action> shutdownCallbacks = [];
    private readonly List<Action> postShutdownCallbacks = [];

    /// <summary>Registers a predicate that may cancel an ordinary application quit.</summary>
    /// <param name="callback">Returns <see langword="true"/> to allow the quit.</param>
    /// <returns>This builder.</returns>
    /// <remarks>Forced teardown after a fatal host or renderer failure bypasses this predicate.</remarks>
    public SharpiteBuilder ShouldQuit(Func<bool> callback)
    {
        ArgumentNullException.ThrowIfNull(callback);
        quitPredicates.Add(callback);
        return this;
    }

    /// <summary>Registers a callback that runs once after an accepted quit begins.</summary>
    /// <param name="callback">Cleanup work to run in registration order.</param>
    /// <returns>This builder.</returns>
    public SharpiteBuilder OnShutdown(Action callback)
    {
        ArgumentNullException.ThrowIfNull(callback);
        shutdownCallbacks.Add(callback);
        return this;
    }

    /// <summary>Registers a callback that runs once after application cleanup completes.</summary>
    /// <param name="callback">Final notification work. The app is no longer usable at this point.</param>
    /// <returns>This builder.</returns>
    public SharpiteBuilder PostShutdown(Action callback)
    {
        ArgumentNullException.ThrowIfNull(callback);
        postShutdownCallbacks.Add(callback);
        return this;
    }

    internal Func<bool>[] GetQuitPredicates() => quitPredicates.ToArray();
    internal Action[] GetShutdownCallbacks() => shutdownCallbacks.ToArray();
    internal Action[] GetPostShutdownCallbacks() => postShutdownCallbacks.ToArray();
}

public sealed partial class SharpiteApp
{
    private int lifecycleDecision;
    private int quitApproved;
    private int shutdownCallbacksStarted;
    private int postShutdownCallbacksStarted;
    internal bool QuitApproved => Volatile.Read(ref quitApproved) != 0;
    internal bool QuitInProgress => quitting;

    internal bool AcceptQuit(bool forced)
    {
        if (quitting || QuitApproved) return false;
        if (!forced && Interlocked.CompareExchange(ref lifecycleDecision, 1, 0) != 0) return false;
        if (!forced)
        {
            try
            {
                foreach (var callback in builder.GetQuitPredicates())
                    if (!callback())
                    {
                        Volatile.Write(ref lifecycleDecision, 0);
                        return false;
                    }
            }
            catch (Exception ex)
            {
                Volatile.Write(ref lifecycleDecision, 0);
                Report(new("lifecycle", ex.Message, Exception: ex));
                return false;
            }
        }

        Volatile.Write(ref quitApproved, 1);
        RunShutdownCallbacks();
        return true;
    }

    private void RunShutdownCallbacks()
    {
        if (Interlocked.Exchange(ref shutdownCallbacksStarted, 1) != 0) return;
        foreach (var callback in builder.GetShutdownCallbacks())
        {
            try { callback(); }
            catch (Exception ex) { Report(new("shutdown", ex.Message, Exception: ex)); }
        }
    }

    private void RunPostShutdownCallbacks()
    {
        if (Volatile.Read(ref shutdownCallbacksStarted) == 0) return;
        if (Interlocked.Exchange(ref postShutdownCallbacksStarted, 1) != 0) return;
        foreach (var callback in builder.GetPostShutdownCallbacks())
        {
            try { callback(); }
            catch (Exception ex) { Report(new("post-shutdown", ex.Message, Exception: ex)); }
        }
    }
}
