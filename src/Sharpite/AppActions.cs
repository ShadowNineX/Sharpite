namespace Sharpite;

/// <summary>Declares application tasks for the Windows Jump List and macOS Dock menu.</summary>
public sealed class AppActionBuilder
{
    private readonly Dictionary<string, (string Title, Action<SharpiteApp>? Callback)> entries = new(StringComparer.Ordinal);

    /// <summary>Adds a task that can open this app or send its ID to a running instance.</summary>
    /// <param name="id">A stable, case-sensitive ID of up to 64 ASCII letters, digits, hyphens or underscores.</param>
    /// <param name="title">The task label displayed by the shell.</param>
    /// <param name="selected">Optional UI thread callback. Treat the ID as untrusted launch input.</param>
    /// <returns>This builder. Up to ten tasks can be registered.</returns>
    public AppActionBuilder Item(string id, string title, Action<SharpiteApp>? selected = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        ArgumentException.ThrowIfNullOrWhiteSpace(title);
        if (id.Length > 64 || id.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not '-' and not '_'))
            throw new ArgumentException("Expected letters, digits, underscores or hyphens.", nameof(id));
        if (title.Length > 128 || title.Any(char.IsControl))
            throw new ArgumentException("Expected a single-line title of at most 128 characters.", nameof(title));
        if (entries.Count == 10) throw new InvalidOperationException("The shell menu can contain at most ten tasks.");
        if (!entries.TryAdd(id, (title.Trim(), selected)))
            throw new ArgumentException("Task IDs must be unique.", nameof(id));
        return this;
    }

    internal string[] Ids => [.. entries.Keys];

    internal (string Id, string Title)[] Select(string[] ids)
    {
        if (ids.Length > entries.Count || ids.Distinct(StringComparer.Ordinal).Count() != ids.Length)
            throw new ArgumentException("Select each registered task at most once.", nameof(ids));
        return ids.Select(id => entries.TryGetValue(id, out var item)
            ? (id, item.Title) : throw new ArgumentException("Unknown task ID.", nameof(ids))).ToArray();
    }

    internal string? FromArguments(string[] arguments)
    {
        const string prefix = "--sharpite-action=";
        if (arguments is not [var arg] || !arg.StartsWith(prefix, StringComparison.Ordinal)) return null;
        var id = arg[prefix.Length..];
        return entries.ContainsKey(id) ? id : null;
    }

    internal bool TryGet(string id, out Action<SharpiteApp>? callback)
    {
        var found = entries.TryGetValue(id, out var item);
        callback = item.Callback;
        return found;
    }
}

public sealed partial class SharpiteBuilder
{
    internal AppActionBuilder? AppActions;

    /// <summary>Configures Windows Jump List tasks and the macOS Dock menu. An empty menu clears previous tasks.</summary>
    /// <param name="configure">Declares the allowed task IDs, labels and optional handlers.</param>
    /// <returns>This builder. Use <see cref="UseSingleInstance"/> to forward Windows launches to the running app.</returns>
    public SharpiteBuilder UseAppActions(Action<AppActionBuilder> configure)
    {
        ArgumentNullException.ThrowIfNull(configure);
        var actions = new AppActionBuilder();
        configure(actions);
        AppActions = actions;
        return this;
    }
}

public sealed partial class SharpiteApp
{
    /// <summary>The registered Jump List action that started this process, if any.</summary>
    public string? InitialAppAction => builder.AppActions?.FromArguments(builder.Arguments);

    /// <summary>Raised for a later Jump List launch or a Dock menu selection.</summary>
    public event Action<string>? AppActionInvoked;

    /// <summary>Gets the IDs registered by the host, including hidden tasks.</summary>
    public string[] GetAppActions() => builder.AppActions?.Ids ?? [];

    /// <summary>Replaces the visible shell tasks in the supplied order. Pass no IDs to clear the menu.</summary>
    /// <param name="ids">A subset of the IDs registered through <see cref="SharpiteBuilder.UseAppActions"/>.</param>
    /// <returns>A task completed after the desktop accepts the menu.</returns>
    public Task SetVisibleAppActionsAsync(params string[] ids)
    {
        ArgumentNullException.ThrowIfNull(ids);
        var copy = ids.ToArray();
        return DispatchAsync(() => SetVisibleAppActions(copy));
    }

    internal void SetVisibleAppActions(string[] ids)
    {
        var menu = builder.AppActions ?? throw new InvalidOperationException("Register application tasks first.");
        var actions = menu.Select(ids);
        if (OperatingSystem.IsWindowsVersionAtLeast(10))
        {
            WindowsShell.SetJumpList(actions);
            return;
        }
        if (OperatingSystem.IsMacOS() && MacDock.SetActions(MainWindow.Id, actions)) return;
        throw new PlatformNotSupportedException("The desktop could not update this application's shell menu.");
    }

    private void InstallAppActions()
    {
        if (builder.AppActions is null || !(OperatingSystem.IsWindows() || OperatingSystem.IsMacOS())) return;
        try { SetVisibleAppActions(GetAppActions()); }
        catch (PlatformNotSupportedException error) { Report(new("appActions", error.Message, Exception: error)); }
    }

    internal void InvokeAppAction(string? id, bool initial = false)
    {
        if (id is null || quitting || builder.AppActions is not { } menu || !menu.TryGet(id, out var callback)) return;
        if (callback is not null) ActivationCallback(() => callback(this));
        if (initial) return;
        if (AppActionInvoked is { } handlers)
            foreach (Action<string> handler in handlers.GetInvocationList())
                ActivationCallback(() => handler(id));
        ActivationCallback(() => Broadcast("appActions.invoked", id));
    }
}
