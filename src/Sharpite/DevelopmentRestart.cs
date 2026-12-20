namespace Sharpite;

// The development supervisor checks a per-child marker after that child exits.
// This leaves all application exit codes available and retains the existing frontend server.
internal static class DevelopmentRestart
{
    internal const string Variable = "SHARPITE_DEV_RESTART";

    internal static string PathFor(Guid launch) => Path.Combine(Path.GetTempPath(), $"sharpite-dev-{launch:N}.restart");

    internal static string? TakeRequestPath()
    {
        if (!Guid.TryParseExact(Environment.GetEnvironmentVariable(Variable), "N", out var launch)) return null;
        // A process launched by the app should never signal a restart for its parent.
        Environment.SetEnvironmentVariable(Variable, null);
        return PathFor(launch);
    }
}
