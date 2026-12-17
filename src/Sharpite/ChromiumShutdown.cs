namespace Sharpite;

internal sealed class ChromiumShutdown
{
    private volatile bool finalizing;

    internal bool Finalizing => finalizing;

    internal void Observe(BrowserPacket packet)
    {
        if (packet is { Command: BrowserCommand.Finalizing, WindowId: 0, Number: 0, Text.Length: 0, Data.Length: 0 })
            finalizing = true;
    }

    // Keep the original responsiveness deadline. Only a helper that has left
    // its message loop can spend additional time flushing CEF's profile.
    internal bool WaitForExit(Func<int, bool> wait) => wait(5000) || (finalizing && wait(10000));
}
