using System.Text.Json;

namespace Sharpite;

public sealed partial class WindowOptions
{
    internal readonly List<OpenerRule> OpenerRules = [];
    internal readonly List<OpenerUrlRule> OpenerUrlRules = [];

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
