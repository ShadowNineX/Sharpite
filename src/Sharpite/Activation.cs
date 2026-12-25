using System.Collections.Concurrent;

namespace Sharpite;

public sealed partial class SharpiteBuilder
{
    internal bool SingleInstance;
    internal readonly HashSet<string> DeepLinkSchemes = new(StringComparer.OrdinalIgnoreCase);
    internal readonly HashSet<string> OpenFileExtensions = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Forwards subsequent launches to the first instance for this user and app ID.</summary>
    /// <param name="enabled">Whether to enable single-instance activation.</param>
    /// <returns>This builder.</returns>
    public SharpiteBuilder UseSingleInstance(bool enabled = true) { SingleInstance = enabled; return this; }

    /// <summary>Recognizes absolute links with this URI scheme in launch arguments.</summary>
    /// <param name="scheme">An RFC 3986 URI scheme, without a colon.</param>
    /// <returns>This builder.</returns>
    public SharpiteBuilder DeepLink(string scheme)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(scheme);
        if (!Uri.CheckSchemeName(scheme)) throw new ArgumentException("Invalid URI scheme.", nameof(scheme));
        DeepLinkSchemes.Add(scheme);
        return this;
    }

    /// <summary>Recognizes opened documents with this extension in launch arguments and native open events.</summary>
    /// <param name="extension">The file extension without its leading dot.</param>
    /// <returns>This builder.</returns>
    public SharpiteBuilder HandleFileExtension(string extension)
    {
        ArgumentNullException.ThrowIfNull(extension);
        if (!AssociationExtension.IsValid(extension))
            throw new ArgumentException("Use a file extension with 1 to 63 ASCII letters, digits or hyphens, starting with a letter or digit.", nameof(extension));
        OpenFileExtensions.Add(extension);
        return this;
    }
}

public sealed partial class SharpiteApp
{
    private ActivationEndpoint? activation;
    private readonly ConcurrentQueue<string[]> pendingActivations = new();
    private readonly ConcurrentQueue<(string? Link, string? File)> pendingNativeOpens = new();
    private readonly object activationGate = new();
    private readonly List<string> initialOpenUrls = [];
    private readonly List<string> initialOpenFiles = [];
    private int activationReady, activationStopped, pendingActivationCount;

    /// <summary>Occurs on the UI thread when a later launch forwards its arguments.</summary>
    public event Action<string[]>? Activated;
    /// <summary>Occurs on the UI thread for each recognized link in a later launch.</summary>
    public event Action<string>? DeepLinkOpened;
    /// <summary>Occurs on the UI thread for each recognized file opened after startup.</summary>
    public event Action<string>? FileOpened;
    /// <summary>Returns a copy of the arguments supplied to the initial launch.</summary>
    public string[] GetInitialArguments() => (string[])builder.Arguments.Clone();
    /// <summary>Returns recognized deep links from the initial launch.</summary>
    public string[] GetInitialDeepLinks() { lock (activationGate) return FindDeepLinks(builder.Arguments).Concat(initialOpenUrls).ToArray(); }
    /// <summary>Returns recognized file paths from launch arguments and native opens received before main window readiness.</summary>
    /// <remarks>Preserves launch argument order and repetitions. Native startup notifications add only new paths.</remarks>
    public string[] GetInitialFiles()
    {
        lock (activationGate)
        {
            var files = FindFiles(builder.Arguments).ToList();
            if (initialOpenFiles.Count == 0) return files.ToArray();
            // AppKit can also deliver a command-line document through application:openFiles:.
            var seen = new HashSet<string>(files, StringComparer.Ordinal);
            foreach (var path in initialOpenFiles)
                if (seen.Add(path)) files.Add(path);
            return files.ToArray();
        }
    }
    private string[] FindDeepLinks(IEnumerable<string> args) => args.Where(value =>
        Uri.TryCreate(value, UriKind.Absolute, out var uri) && builder.DeepLinkSchemes.Contains(uri.Scheme)).ToArray();
    private IEnumerable<string> FindFiles(IEnumerable<string> args)
    {
        if (builder.OpenFileExtensions.Count == 0) yield break;
        foreach (var argument in args)
            if (FindFile(argument) is { } path) yield return path;
    }

    private string? FindFile(string value)
    {
        if (value.Length > 65536 || builder.OpenFileExtensions.Count == 0) return null;
        string path = value;
        if (!Path.IsPathFullyQualified(path))
        {
            if (!value.StartsWith("file://", StringComparison.OrdinalIgnoreCase) ||
                !Uri.TryCreate(value, UriKind.Absolute, out var uri) || !uri.IsFile || !uri.IsLoopback ||
                uri.UserInfo.Length != 0 || uri.Query.Length != 0 || uri.Fragment.Length != 0)
                return null;
            path = uri.LocalPath;
        }
        if (path.IndexOf('\0') >= 0 || !Path.IsPathFullyQualified(path)) return null;
        var extension = Path.GetExtension(path);
        return extension.Length > 1 && builder.OpenFileExtensions.Contains(extension[1..]) ? path : null;
    }

    private bool StartActivation()
    {
        if (!builder.SingleInstance) return true;
        activation = ActivationEndpoint.Start(builder.AppId, ReceiveActivation, builder.Arguments, out bool primary,
            ex => Post(() => Report(new("activation", ex.Message, Exception: ex))));
        return primary;
    }
    private bool ReceiveActivation(string[] args)
    {
        lock (activationGate)
        {
            if (Volatile.Read(ref activationStopped) != 0) return false;
            if (Interlocked.Increment(ref pendingActivationCount) > 128) { Interlocked.Decrement(ref pendingActivationCount); return false; }
            pendingActivations.Enqueue(args);
        }
        ScheduleActivations();
        return true;
    }
    // AppKit can deliver opened documents and links before the first window exists.
    private bool ReceiveOpenUrl(string url)
    {
        if (url.Length > 65536) return false;
        string? link = FindDeepLinks([url]).FirstOrDefault();
        string? file = FindFile(url);
        if (link is null && file is null) return false;
        lock (activationGate)
        {
            if (Volatile.Read(ref activationStopped) != 0) return false;
            if (activationReady == 0)
            {
                bool accepted = false;
                if (link is not null && initialOpenUrls.Count < 128) { initialOpenUrls.Add(link); accepted = true; }
                if (file is not null && initialOpenFiles.Count < 128) { initialOpenFiles.Add(file); accepted = true; }
                return accepted;
            }
            if (Interlocked.Increment(ref pendingActivationCount) > 128) { Interlocked.Decrement(ref pendingActivationCount); return false; }
            pendingNativeOpens.Enqueue((link, file));
        }
        ScheduleActivations();
        return true;
    }
    private void ActivationReady()
    {
        lock (activationGate)
        {
            if (activationReady != 0) return;
            Volatile.Write(ref activationReady, 1);
        }
        InvokeAppAction(InitialAppAction, initial: true);
        ScheduleActivations();
    }
    private void ScheduleActivations()
    {
        if (Volatile.Read(ref activationReady) == 0 || Volatile.Read(ref activationStopped) != 0) return;
        Post(DrainActivations);
    }
    private void ActivationCallback(Action action)
    {
        try { action(); }
        catch (Exception ex) { Report(new("activation", ex.Message, Exception: ex)); }
    }
    private void NotifyDeepLink(string link)
    {
        if (DeepLinkOpened is { } handlers)
            foreach (Action<string> handler in handlers.GetInvocationList())
                ActivationCallback(() => handler(link));
        ActivationCallback(() => Broadcast("activation.deepLink", link));
    }
    private void NotifyFileOpened(string path)
    {
        if (FileOpened is { } handlers)
            foreach (Action<string> handler in handlers.GetInvocationList())
                ActivationCallback(() => handler(path));
        ActivationCallback(() => Broadcast("activation.fileOpened", path));
    }
    private void DrainActivations()
    {
        while (Volatile.Read(ref activationStopped) == 0 && pendingActivations.TryDequeue(out var args))
        {
            Interlocked.Decrement(ref pendingActivationCount);
            ActivationCallback(RestoreMainWindow);
            if (Activated is { } handlers)
                foreach (Action<string[]> handler in handlers.GetInvocationList())
                    ActivationCallback(() => handler((string[])args.Clone()));
            ActivationCallback(() => Broadcast("activation.activated", args));
            InvokeAppAction(builder.AppActions?.FromArguments(args));
            foreach (var link in FindDeepLinks(args)) NotifyDeepLink(link);
            foreach (var file in FindFiles(args)) NotifyFileOpened(file);
        }
        while (Volatile.Read(ref activationStopped) == 0 && pendingNativeOpens.TryDequeue(out var open))
        {
            Interlocked.Decrement(ref pendingActivationCount);
            ActivationCallback(RestoreMainWindow);
            if (open.Link is { } link) NotifyDeepLink(link);
            if (open.File is { } file) NotifyFileOpened(file);
        }
    }
    private void StopActivation()
    {
        lock (activationGate) Volatile.Write(ref activationStopped, 1);
        activation?.Dispose(); activation = null;
        while (pendingActivations.TryDequeue(out _)) Interlocked.Decrement(ref pendingActivationCount);
        while (pendingNativeOpens.TryDequeue(out _)) Interlocked.Decrement(ref pendingActivationCount);
    }
}
