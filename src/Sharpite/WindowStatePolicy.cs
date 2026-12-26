namespace Sharpite;

/// <summary>Filters a batch window state operation to selected configured windows and parts.</summary>
public sealed record WindowStateBatchOptions
{
    /// <summary>Exact window names to include, or null to include every configured open window.</summary>
    public IReadOnlyCollection<string>? Names { get; init; }
    /// <summary>Parts to process, intersected with each window's configured parts.</summary>
    public WindowStateParts Parts { get; init; } = WindowStateParts.All;

    internal HashSet<string>? SnapshotNames()
    {
        WindowOptions.ValidateStateParts(Parts);
        if (Names is null) return null;
        var result = new HashSet<string>(StringComparer.Ordinal);
        foreach (var name in Names)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(name);
            result.Add(name);
        }
        return result;
    }
}

public sealed partial class WindowOptions
{
    internal bool RestoreStateOnStartup = true;
    internal bool SaveStateOnClose = true;

    /// <summary>Configures remembered parts and whether startup restoration and close-time saving run automatically.</summary>
    /// <param name="parts">State eligible for automatic and app-wide operations.</param>
    /// <param name="restoreOnStartup">Restore configured state when the window opens.</param>
    /// <param name="saveOnClose">Save configured state on close or application shutdown.</param>
    /// <returns>This configuration.</returns>
    public WindowOptions ConfigureStatePersistence(WindowStateParts parts, bool restoreOnStartup = true, bool saveOnClose = true)
    {
        ValidateStateParts(parts);
        RememberedParts = parts;
        RestoreStateOnStartup = restoreOnStartup;
        SaveStateOnClose = saveOnClose;
        return this;
    }
}

public sealed partial class SharpiteApp
{
    /// <summary>Saves selected state for configured, currently open windows on the UI thread.</summary>
    /// <param name="options">Optional exact-name and state-part filter.</param>
    /// <returns>A result for each selected configured window indicating whether any state was saved.</returns>
    /// <remarks>Unconfigured and closed windows are skipped. Existing unselected saved fields are preserved.</remarks>
    public Task<IReadOnlyDictionary<string, bool>> SaveWindowStatesAsync(WindowStateBatchOptions? options = null) =>
        ProcessWindowStates(options, restore: false);

    /// <summary>Restores selected state for configured, currently open windows on the UI thread.</summary>
    /// <param name="options">Optional exact-name and state-part filter.</param>
    /// <returns>A result for each selected configured window indicating whether any state was applied.</returns>
    /// <remarks>Normal window-state restoration limitations, including compositor placement and visibility safeguards, apply.</remarks>
    public Task<IReadOnlyDictionary<string, bool>> RestoreWindowStatesAsync(WindowStateBatchOptions? options = null) =>
        ProcessWindowStates(options, restore: true);

    private Task<IReadOnlyDictionary<string, bool>> ProcessWindowStates(WindowStateBatchOptions? options, bool restore)
    {
        options ??= new();
        var names = options.SnapshotNames();
        var parts = options.Parts;
        return OnUiAsync<IReadOnlyDictionary<string, bool>>(() =>
        {
            var result = new Dictionary<string, bool>(StringComparer.Ordinal);
            foreach (var window in Windows)
            {
                if (window.Options.RememberedParts == WindowStateParts.None || names is not null && !names.Contains(window.Name)) continue;
                result.Add(window.Name, restore ? window.RestoreConfiguredPlacement(parts) : window.SaveConfiguredPlacement(parts));
            }
            return result;
        });
    }
}
