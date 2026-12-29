using System.Text.Json;

namespace Sharpite;

public sealed partial class WindowOptions
{
    internal readonly List<OpenerRule> OpenerRules = [];
    internal readonly List<OpenerUrlRule> OpenerUrlRules = [];
    private readonly List<(string Handler, OpenerRule Rule)> namedOpenerPaths = [];
    private readonly List<(string Handler, OpenerUrlRule Rule)> namedOpenerUrls = [];

    /// <summary>Allows a local page to open an absolute local path with a registered application.</summary>
    /// <param name="handler">The name supplied to <see cref="SharpiteBuilder.RegisterOpener"/>.</param>
    /// <param name="path">The file or directory to grant.</param>
    /// <param name="includeDescendants">Whether the grant includes a directory's descendants.</param>
    /// <returns>These options.</returns>
    public WindowOptions AllowOpenerPathWith(string handler, string path, bool includeDescendants = false) =>
        AddNamedOpenerPath(handler, path, includeDescendants, allowed: true);

    /// <summary>Excludes an absolute local path from a registered application's grants in this window.</summary>
    /// <param name="handler">The name supplied to <see cref="SharpiteBuilder.RegisterOpener"/>.</param>
    /// <param name="path">The file or directory to exclude.</param>
    /// <param name="includeDescendants">Whether the exclusion includes a directory's descendants.</param>
    /// <returns>These options.</returns>
    public WindowOptions DenyOpenerPathWith(string handler, string path, bool includeDescendants = false) =>
        AddNamedOpenerPath(handler, path, includeDescendants, allowed: false);

    /// <summary>Allows a local page to open an external URL with a registered application.</summary>
    /// <param name="handler">The name supplied to <see cref="SharpiteBuilder.RegisterOpener"/>.</param>
    /// <param name="url">The absolute URL to grant.</param>
    /// <param name="includeDescendants">Whether to also grant paths below a hierarchical URL.</param>
    /// <returns>These options.</returns>
    public WindowOptions AllowOpenerUrlWith(string handler, string url, bool includeDescendants = false) =>
        AddNamedOpenerUrl(handler, url, includeDescendants, allowed: true);

    /// <summary>Excludes an external URL from a registered application's grants in this window.</summary>
    /// <param name="handler">The name supplied to <see cref="SharpiteBuilder.RegisterOpener"/>.</param>
    /// <param name="url">The absolute URL to exclude.</param>
    /// <param name="includeDescendants">Whether to also exclude paths below a hierarchical URL.</param>
    /// <returns>These options.</returns>
    public WindowOptions DenyOpenerUrlWith(string handler, string url, bool includeDescendants = false) =>
        AddNamedOpenerUrl(handler, url, includeDescendants, allowed: false);

    private WindowOptions AddNamedOpenerPath(string handler, string path, bool descendants, bool allowed)
    {
        DesktopOpenerHandler.ValidateName(handler);
        namedOpenerPaths.Add((handler, OpenerRule.Create(path, OpenerAccess.Open, descendants, allowed)));
        return this;
    }

    private WindowOptions AddNamedOpenerUrl(string handler, string url, bool descendants, bool allowed)
    {
        DesktopOpenerHandler.ValidateName(handler);
        namedOpenerUrls.Add((handler, OpenerUrlRule.Create(url, descendants, allowed)));
        return this;
    }

    internal bool AllowsNamedOpener(bool isUrl, IReadOnlyDictionary<string, DesktopOpenerHandler> handlers) => isUrl
        ? namedOpenerUrls.Any(entry => entry.Rule.Allowed && handlers.ContainsKey(entry.Handler))
        : namedOpenerPaths.Any(entry => entry.Rule.Allowed && handlers.ContainsKey(entry.Handler));

    internal OpenerRule[] SnapshotNamedOpenerPathRules(string handler) =>
        namedOpenerPaths.Where(entry => entry.Handler == handler).Select(entry => entry.Rule).ToArray();

    internal Uri AuthorizeNamedOpenerUrl(string handler, string url) =>
        DesktopOpenerUrl.Authorize(url, namedOpenerUrls.Where(entry => entry.Handler == handler).Select(entry => entry.Rule).ToArray());

    /// <summary>Allows a local page to hand a URL to the desktop's default application.</summary>
    /// <param name="url">The absolute URL to grant.</param>
    /// <param name="includeDescendants">Whether to also grant paths below a hierarchical URL.</param>
    /// <returns>These options.</returns>
    public WindowOptions AllowOpenerUrl(string url, bool includeDescendants = false)
    {
        OpenerUrlRules.Add(OpenerUrlRule.Create(url, includeDescendants, allowed: true));
        return this;
    }

    /// <summary>Excludes a URL from a local page's external application handoff grants.</summary>
    /// <param name="url">The absolute URL to exclude.</param>
    /// <param name="includeDescendants">Whether to also exclude paths below a hierarchical URL.</param>
    /// <returns>These options.</returns>
    public WindowOptions DenyOpenerUrl(string url, bool includeDescendants = false)
    {
        OpenerUrlRules.Add(OpenerUrlRule.Create(url, includeDescendants, allowed: false));
        return this;
    }

    /// <summary>Allows a local page to open or reveal an absolute local path.</summary>
    /// <param name="path">The file or directory to grant.</param>
    /// <param name="access">The operations the window may perform.</param>
    /// <param name="includeDescendants">Whether the grant includes a directory's descendants.</param>
    /// <returns>These options.</returns>
    public WindowOptions AllowOpenerPath(string path, OpenerAccess access, bool includeDescendants = false)
    {
        OpenerRules.Add(OpenerRule.Create(path, access, includeDescendants, allowed: true));
        return this;
    }

    /// <summary>Excludes an absolute local path from the page's opener grants.</summary>
    /// <param name="path">The file or directory to exclude.</param>
    /// <param name="access">The operations to exclude.</param>
    /// <param name="includeDescendants">Whether the exclusion includes a directory's descendants.</param>
    /// <returns>These options.</returns>
    public WindowOptions DenyOpenerPath(string path, OpenerAccess access, bool includeDescendants = false)
    {
        OpenerRules.Add(OpenerRule.Create(path, access, includeDescendants, allowed: false));
        return this;
    }
}

public sealed partial class SharpiteApp
{
    internal IReadOnlyDictionary<string, DesktopOpenerHandler> OpenerHandlers { get; }

    /// <summary>Requests that a registered desktop application open an existing local file or directory.</summary>
    /// <param name="path">An absolute local path.</param>
    /// <param name="handler">The name supplied to <see cref="SharpiteBuilder.RegisterOpener"/>.</param>
    /// <returns>Whether the named application handoff was accepted.</returns>
    public Task<bool> OpenPathWithAsync(string path, string handler)
    {
        path = DesktopOpener.Normalize(path);
        if (OperatingSystem.IsMacOS()) path = DesktopOpener.ConfiguredPath(path);
        var application = GetNamedOpener(handler);
        return OnUiAsync(() => OpenNamedOnUiAsync(application, path, null)).Unwrap();
    }

    /// <summary>Requests that a registered desktop application open an external URL.</summary>
    /// <param name="url">An absolute URL for an external application without embedded credentials.</param>
    /// <param name="handler">The name supplied to <see cref="SharpiteBuilder.RegisterOpener"/>.</param>
    /// <returns>Whether the named application handoff was accepted.</returns>
    public Task<bool> OpenExternalUriWithAsync(string url, string handler)
    {
        var (address, _) = DesktopOpenerUrl.Parse(url);
        var application = GetNamedOpener(handler);
        return OnUiAsync(() => OpenNamedOnUiAsync(application, null, address)).Unwrap();
    }

    private DesktopOpenerHandler GetNamedOpener(string handler)
    {
        DesktopOpenerHandler.ValidateName(handler);
        return OpenerHandlers.TryGetValue(handler, out var application)
            ? application : throw new ArgumentException("The opener is not registered.", nameof(handler));
    }

    internal Task<bool> OpenNamedOnUiAsync(DesktopOpenerHandler application, string? path, Uri? address,
        Action? beforeWindowsInvoke = null, Action? beforeLinuxPathLaunch = null, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        if (OperatingSystem.IsLinux())
        {
            return Task.Run(() =>
            {
                if (!OperatingSystem.IsLinux() || !Available()) return false;
                return address is null ? LinuxNamedOpener.OpenPath(application.ApplicationPath, path!, token, beforeLinuxPathLaunch)
                    : LinuxNamedOpener.OpenUri(application.ApplicationPath, address.AbsoluteUri, token);
            }, token);
        }

        if (!Available()) return Task.FromResult(false);
        if (OperatingSystem.IsWindowsVersionAtLeast(10))
            return Task.FromResult(address is null ? WindowsNamedOpener.OpenPath(path!, application.ApplicationPath, beforeWindowsInvoke)
                : WindowsNamedOpener.OpenUrl(address, application.ApplicationPath, beforeWindowsInvoke));
        if (OperatingSystem.IsMacOS())
            return MacNamedOpener.OpenAsync(application.ApplicationPath, address?.AbsoluteUri ?? path!, address is null, token);
        throw new PlatformNotSupportedException();

        bool Available() => application.IsAvailable() && (path is null || File.Exists(path) || Directory.Exists(path));
    }

    /// <summary>Requests that the desktop open a URL with the system's default application for its scheme.</summary>
    /// <param name="url">An absolute URL for an external application without embedded credentials.</param>
    /// <returns>Whether the desktop accepted the request.</returns>
    public Task<bool> OpenExternalUriAsync(string url)
    {
        var (address, _) = DesktopOpenerUrl.Parse(url);
        return RunOpener(() => DesktopOpenerUrl.Open(address));
    }

    /// <summary>Requests that the desktop open an existing local file or directory using its default application.</summary>
    /// <param name="path">An absolute local path.</param>
    /// <returns>Whether the desktop accepted the request.</returns>
    public Task<bool> OpenPathAsync(string path)
    {
        path = DesktopOpener.Normalize(path);
        return RunOpener(() => (File.Exists(path) || Directory.Exists(path)) && DesktopOpener.Open(path));
    }

    /// <summary>Requests that the default desktop file manager select the specified existing items.</summary>
    /// <param name="paths">One to 64 absolute local paths.</param>
    /// <returns>Whether the desktop accepted the selection request.</returns>
    public Task<bool> RevealPathsAsync(params string[] paths)
    {
        var selection = DesktopOpener.Selection(paths);
        return RunOpener(() => selection.All(path => File.Exists(path) || Directory.Exists(path)) && DesktopOpener.Reveal(selection));
    }

    internal Task<bool> RunOpener(Func<bool> launch, Action? check = null, CancellationToken token = default) => OnUiAsync(() =>
    {
        check?.Invoke();
        // GIO's launching and FileManager1 requests can run off the GTK dispatcher.
        return OperatingSystem.IsLinux() ? Task.Run(launch, token) : Task.FromResult(launch());
    }).Unwrap();
}

public sealed partial class Window
{
    private Export? ResolveOpener(DesktopMethod method, Document sender)
    {
        if (method.Name is "opener.openPathWith" or "opener.openUrlWith") return ResolveNamedOpener(method, sender);
        if (method.Name == "opener.openUrl") return ResolveUrlOpener(method, sender);
        var access = method.Name == "opener.openPath" ? OpenerAccess.Open : OpenerAccess.Reveal;
        bool Allowed() => IsLocalDesktopPage && Options.OpenerRules.Any(rule => rule.Allowed && (rule.Access & access) != 0);
        if (!Allowed()) return null;
        return new(null, true, (services, args, token) => Invoke(services, args, null, token)) { InvokeOptional = Invoke };

        async ValueTask<JsonElement> Invoke(IServiceProvider _, JsonElement args, string? omitted, CancellationToken token)
        {
            method.SuppliedCount(args.GetArrayLength(), omitted);
            var value = args[0];
            string[] requested;
            if (value.ValueKind == JsonValueKind.String) requested = [value.GetString()!];
            else if (access == OpenerAccess.Reveal && value.ValueKind == JsonValueKind.Array &&
                value.GetArrayLength() is > 0 and <= DesktopOpener.MaxSelection)
                requested = value.Deserialize(BridgeJson.Default.StringArray) ?? throw new ArgumentException("Expected paths.");
            else throw new ArgumentException("Expected one path or a bounded reveal selection.");

            var rules = await app.OnUiAsync(() =>
            {
                CheckSender();
                return Options.OpenerRules.ToArray();
            }).ConfigureAwait(false);
            var paths = DesktopOpener.Selection(requested).Select(path => DesktopOpener.Authorize(path, access, rules)).ToArray();
            if (paths.Any(path => path is null)) return JsonSerializer.SerializeToElement(false, BridgeJson.Default.Boolean);
            var resolved = paths.OfType<string>().Distinct(StringComparer.Ordinal).ToArray();
            var accepted = await app.RunOpener(() =>
            {
                token.ThrowIfCancellationRequested();
                return access == OpenerAccess.Open ? DesktopOpener.Open(resolved[0]) : DesktopOpener.Reveal(resolved);
            }, CheckSender, token).ConfigureAwait(false);
            return JsonSerializer.SerializeToElement(accepted, BridgeJson.Default.Boolean);

            void CheckSender()
            {
                token.ThrowIfCancellationRequested();
                if (document != sender || !Allowed()) throw new OperationCanceledException();
            }
        }
    }

    private Export? ResolveNamedOpener(DesktopMethod method, Document sender)
    {
        bool isUrl = method.Name == "opener.openUrlWith";
        bool Allowed() => IsLocalDesktopPage && Options.AllowsNamedOpener(isUrl, app.OpenerHandlers);
        if (!Allowed()) return null;
        return new(null, true, (services, args, token) => Invoke(services, args, null, token)) { InvokeOptional = Invoke };

        async ValueTask<JsonElement> Invoke(IServiceProvider _, JsonElement args, string? omitted, CancellationToken token)
        {
            method.SuppliedCount(args.GetArrayLength(), omitted);
            if (args[0].ValueKind != JsonValueKind.String || args[1].ValueKind != JsonValueKind.String)
                throw new ArgumentException("Expected a target and a registered opener name.");
            var target = args[0].GetString()!;
            var handler = args[1].GetString()!;
            DesktopOpenerHandler.ValidateName(handler);
            if (!isUrl) target = DesktopOpener.Normalize(target);

            var accepted = await app.OnUiAsync(() =>
            {
                CheckSender();
                if (!app.OpenerHandlers.TryGetValue(handler, out var application)) throw new OpenerAccessException();
                Uri? address = isUrl ? Options.AuthorizeNamedOpenerUrl(handler, target) : null;
                OpenerRule[] pathRules = isUrl ? [] : Options.SnapshotNamedOpenerPathRules(handler);
                string? path = isUrl ? null : DesktopOpener.Authorize(target, OpenerAccess.Open, pathRules);
                if (address is null && path is null) return Task.FromResult(false);
                return app.OpenNamedOnUiAsync(application, path, address, CheckBeforeWindowsInvoke,
                    isUrl ? null : () => DesktopOpenerHandler.RecheckPath(target, path!, pathRules), token);

                void CheckBeforeWindowsInvoke()
                {
                    // Shell COM can dispatch queued UI work while resolving the association.
                    CheckSender();
                    if (isUrl) Options.AuthorizeNamedOpenerUrl(handler, target);
                    else DesktopOpenerHandler.RecheckPath(target, path!, Options.SnapshotNamedOpenerPathRules(handler));
                }
            }).Unwrap().ConfigureAwait(false);
            return JsonSerializer.SerializeToElement(accepted, BridgeJson.Default.Boolean);

            void CheckSender()
            {
                token.ThrowIfCancellationRequested();
                if (document != sender || !Allowed()) throw new OperationCanceledException();
            }
        }
    }

    private Export? ResolveUrlOpener(DesktopMethod method, Document sender)
    {
        bool Allowed() => IsLocalDesktopPage && Options.OpenerUrlRules.Any(rule => rule.Allowed);
        if (!Allowed()) return null;
        return new(null, true, (services, args, token) => Invoke(services, args, null, token)) { InvokeOptional = Invoke };

        async ValueTask<JsonElement> Invoke(IServiceProvider _, JsonElement args, string? omitted, CancellationToken token)
        {
            method.SuppliedCount(args.GetArrayLength(), omitted);
            if (args[0].ValueKind != JsonValueKind.String) throw new ArgumentException("Expected a URL.");
            var url = args[0].GetString();
            var address = await app.OnUiAsync(() =>
            {
                CheckSender();
                return DesktopOpenerUrl.Authorize(url, Options.OpenerUrlRules.ToArray());
            }).ConfigureAwait(false);
            var accepted = await app.RunOpener(() =>
            {
                token.ThrowIfCancellationRequested();
                return DesktopOpenerUrl.Open(address);
            }, CheckSender, token).ConfigureAwait(false);
            return JsonSerializer.SerializeToElement(accepted, BridgeJson.Default.Boolean);

            void CheckSender()
            {
                token.ThrowIfCancellationRequested();
                if (document != sender || !Allowed()) throw new OperationCanceledException();
            }
        }
    }
}
