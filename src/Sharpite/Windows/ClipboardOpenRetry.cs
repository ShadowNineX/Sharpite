namespace Sharpite;

// The Windows clipboard is exclusive. A monitor or another browser process may briefly hold it.
// Limit the retry to 100 ms of waiting on the UI thread, and never retry permanent errors.
internal static class ClipboardOpenRetry
{
    internal static int? TryOpen(Func<int?> attempt, Action wait)
    {
        const int accessDenied = 5, busy = 170;
        for (int retry = 0; ; retry++)
        {
            var error = attempt();
            if (error is not (accessDenied or busy) || retry == 10) return error;
            wait();
        }
    }
}
