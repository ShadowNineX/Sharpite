using System.Text.Json;

namespace Sharpite;

/// <summary>Trusted metadata and a snapshot of the data for an application binding operation.</summary>
/// <param name="WindowName">The configured window name.</param>
/// <param name="SourceOrigin">The committed document origin.</param>
/// <param name="Platform">The current desktop platform.</param>
/// <param name="Command">The generated binding name.</param>
/// <param name="Operation">Invoke, stream, subscribe, event, or request.</param>
/// <param name="Arguments">A read-only JSON snapshot, when the operation has data.</param>
/// <param name="Omitted">The invocation's omission mask, or null when no arguments were omitted.</param>
public sealed record BindingPolicyContext(string WindowName, string SourceOrigin, string Platform,
    string Command, string Operation, JsonElement? Arguments, string? Omitted);

public sealed partial class WindowOptions
{
    internal Func<BindingPolicyContext, bool>? BindingPolicy;

    /// <summary>Restricts generated application bindings for this window. Exceptions deny the operation.</summary>
    /// <param name="policy">A trusted, nonblocking predicate; null removes the restriction.</param>
    /// <returns>This configuration.</returns>
    public WindowOptions UseBindingPolicy(Func<BindingPolicyContext, bool>? policy)
    {
        BindingPolicy = policy;
        return this;
    }
}

internal static class BindingPolicyEvaluator
{
    internal static string Platform => OperatingSystem.IsWindows() ? "windows" : OperatingSystem.IsMacOS() ? "macos" :
        OperatingSystem.IsLinux() ? "linux" : "other";

    internal static bool Allows(Func<BindingPolicyContext, bool>? policy, string window, string origin,
        string name, string operation, JsonElement? data, string? omitted = null)
    {
        if (policy is null) return true;
        try
        {
            return policy(new(window, origin, Platform, name, operation, data?.Clone(), omitted));
        }
        catch { return false; }
    }
}
