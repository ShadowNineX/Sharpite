using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using System.Runtime.ExceptionServices;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Sharpite;

internal static class Diagnostics
{
    internal static readonly bool Enabled = Environment.GetEnvironmentVariable("SHARPITE_TRACE") == "1";
}

/// <summary>Owns the desktop event loop, windows, and root service provider.</summary>
public sealed partial class SharpiteApp : IDisposable, IAsyncDisposable
{
    private static SharpiteApp? current;
    private readonly ConcurrentQueue<Action> queue = new();
    // Exported services run on worker threads and may look up a window while
    // the UI thread is opening or closing another one.
    private readonly ConcurrentDictionary<int, Window> windows = new();
    private readonly CancellationTokenSource stopped = new();
    private readonly IServiceProvider services;
    private readonly Microsoft.Extensions.Hosting.IHost host;
    private readonly SharpiteBuilder builder;
    private readonly List<Task> disposals = [];
    private readonly string launchDirectory = Environment.CurrentDirectory;
    private Action? restart;
    private int? requestedExitCode;
    private string? updateReadyPipe = OperatingSystem.IsLinux() || OperatingSystem.IsMacOS() || OperatingSystem.IsWindows()
        ? UpdateReadiness.TakeHandoff() : null;
    private Task? cleanupTask;
    private int uiThread = Environment.CurrentManagedThreadId;
    private AssetStore? assets;
    private FileSystemWatcher? watcher;
    private Timer? reload;
    private bool trayActive;
    private readonly bool webView2SingleSignOn;
    private readonly bool runWithoutWindows;
    private volatile bool quitting;
    private volatile bool running;
    private int nextWindow;

    /// <summary>Creates a builder for a desktop app.</summary>
    /// <param name="args">Application arguments supplied to activation and deep-link handlers.</param>
    /// <returns>A new builder.</returns>
    public static SharpiteBuilder CreateBuilder(string[]? args = null) =>
        new(args);
    /// <summary>Gets the root service provider. Resolve scoped services from a scope rather than this provider.</summary>
    public IServiceProvider Services => services;
    internal AssetStore Assets => assets ?? throw new InvalidOperationException("The app has not started.");
    internal IReadOnlySet<Type> Exports => builder.Exports;
    internal bool IsUiThread => Environment.CurrentManagedThreadId == uiThread;
    internal bool HasActiveTray => trayActive;

    internal SharpiteApp(SharpiteBuilder builder)
    {
        builder.ValidateLocalhost();
        startLocalhost = builder.LocalhostFactory;
        this.builder = builder;
        Backend = builder.Backend;
        LinuxLauncherDesktopFile = builder.LinuxLauncherDesktopFile;
        webView2SingleSignOn = builder.WebView2SingleSignOn;
        runWithoutWindows = builder.RunWithoutWindows;
        if (webView2SingleSignOn && (!Native.Windows || Backend != WebViewBackend.System))
            throw new InvalidOperationException("Windows account single sign-on requires the Windows system webview backend.");
        Info = GetInfo(builder);
        Notifications = new(Info, DispatchAsync, Native.RequestNotification, Report, stopped.Token);
        Updater = CreateDesktopUpdater(builder.UpdateFeed);
        AssetHandler = builder.BuildAssetHandler();
        resourceSchemes = new(builder.ResourceSchemes, StringComparer.Ordinal);
        if (builder.UpdateFeed is not null) updateWindowScheme = RegisterUpdateWindow();
        Settings = SettingsStore.ForApp(builder.AppId);
        stores = CreateStores(builder);
        fileRoots = new(builder.FileRoots, StringComparer.Ordinal);
        ShellCommands = new Dictionary<string, ShellCommand>(builder.ShellCommands, StringComparer.Ordinal);
        OpenerHandlers = new Dictionary<string, DesktopOpenerHandler>(builder.OpenerHandlers, StringComparer.Ordinal);
        builder.Services.AddSingleton(Settings);
        builder.Services.AddSingleton(this);
        host = builder.BuildHost();
        services = host.Services;
    }

    internal IReadOnlyDictionary<string, ShellCommand> ShellCommands { get; }

    /// <summary>Starts the desktop host and blocks until its event loop exits.</summary>
    /// <remarks>Call on the thread that built the app. On Windows, the host starts an STA thread if needed. Dispose the app after this method returns.</remarks>
    /// <exception cref="InvalidOperationException">The host cannot start or the call is made from the wrong thread.</exception>
    /// <example><code>using var app = builder.Build();
    /// app.Run();</code></example>
    public void Run()
    {
        if (!IsUiThread) throw new InvalidOperationException("Start the app on its creating thread.");
        try { RunHost(); }
        finally
        {
            var update = pendingUpdate;
            pendingUpdate = null;
            if (update is not null)
            {
                try { update.Dispose(); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    Report(new("update", ex.Message, Exception: ex));
                }
            }
        }
        if (requestedExitCode is { } code) Environment.ExitCode = code;
    }

    private void RunHost()
    {
        var hostStarting = false;
        Exception? failure = null;
        try
        {
            if (!StartActivation()) return;
            hostStarting = true;
            host.StartAsync().GetAwaiter().GetResult();
            AppDomain.CurrentDomain.UnhandledException += OnUnhandledException;
            RunOnDesktopThread();
        }
        catch (Exception ex)
        {
            failure = ex;
            Report(new("host", ex.Message, Exception: ex));
            throw;
        }
        finally
        {
            AppDomain.CurrentDomain.UnhandledException -= OnUnhandledException;
            try
            {
                if (hostStarting) host.StopAsync().GetAwaiter().GetResult();
                if (failure is null && restart is not null)
                {
                    Dispose();
                    if (cleanupTask?.IsCompletedSuccessfully != true)
                        throw new TimeoutException("The app did not finish shutting down in time to restart.");
                    pendingUpdate?.Commit();
                }
            }
            catch (Exception stopError) when (failure is not null)
            {
                Report(new("host.stop", stopError.Message, Exception: stopError));
            }
            finally { StopActivation(); }
        }
        try { restart?.Invoke(); }
        catch (Exception ex)
        {
            Report(new("restart", ex.Message, Exception: ex));
            throw;
        }
    }

    private void RunOnDesktopThread()
    {
        if (OperatingSystem.IsWindows() && Thread.CurrentThread.GetApartmentState() != ApartmentState.STA)
        {
            // A top-level C# entry point normally starts in the multithreaded apartment.
            ExceptionDispatchInfo? failure = null;
            var thread = new Thread(() =>
            {
                uiThread = Environment.CurrentManagedThreadId;
                try { RunDesktop(); }
                catch (Exception ex) { failure = ExceptionDispatchInfo.Capture(ex); }
            })
            { Name = "Sharpite UI" };
            thread.SetApartmentState(ApartmentState.STA);
            thread.Start();
            thread.Join();
            failure?.Throw();
            return;
        }
        RunDesktop();
    }

    private void RunDesktop()
    {
        if (Interlocked.CompareExchange(ref current, this, null) is not null)
            throw new InvalidOperationException("Only one desktop host may run per process.");
        try
        {
            var macActivationPolicy = builder.StartupMacActivationPolicy;
            if (macActivationPolicy.HasValue) CheckMacActivationPlatform();
            var fixedWebView2Runtime = builder.FixedWebView2Runtime;
            if (fixedWebView2Runtime is not null)
            {
                if (!Native.Windows || Backend != WebViewBackend.System)
                    throw new InvalidOperationException("A fixed WebView2 runtime requires the Windows system webview backend.");
                fixedWebView2Runtime = WindowsWebView.ResolveFixedRuntime(AppContext.BaseDirectory, fixedWebView2Runtime);
            }
            Native.EnsureCompatible(Native.sp_abi_version);
            assets = AssetStore.Load(InterceptAssets);
            StartLocalhost();
            var browser = Backend == WebViewBackend.Chromium ? ChromiumHost.Prepare() : null;
            if (NativeCallbacks.Initialize(browser is not null, fixedWebView2Runtime, webView2SingleSignOn, macActivationPolicy) == 0)
                throw new InvalidOperationException("Could not start the native desktop host. Check the display and webview prerequisites.");
            macActivationProhibited = macActivationPolicy == MacActivationPolicy.Prohibited;
            usesHotkeyPortal = Native.UseHotkeyPortal(Info.Id);
            SupportsBinaryUploads = browser is not null || Native.sp_supports_upload() == 1;
            if (browser is null) NativeCallbacks.InitializeAssetMiddleware(InterceptAssets, ResourceSchemeNames);
            running = true;
            if (browser is not null) Chromium = new(this, browser);
            NativeCallbacks.SetAppIcon();
            if (builder.IconPath is { } icon && Native.sp_app_icon_file(icon) == 0)
                throw new InvalidOperationException($"Could not load application icon '{icon}'.");
            if (!usesHotkeyPortal)
                foreach (var shortcut in builder.Shortcuts)
                    RegisterShortcut(shortcut.Key, shortcut.Value.Pressed, null, shortcut.Value.Released);
            if (!macActivationProhibited)
                foreach (var options in builder.Definitions.Values) Create(options);
            InstallAppActions();
            if (builder.Tray is { } tray)
            {
                if (tray.Activated is not null) Native.EnableTrayActivation();
                if (Native.Windows && tray.MenuOnLeftClick) WindowsHost.EnableTrayMenuOnLeftClick();
                trayActive = Native.sp_tray(tray.Tip, tray.IconPath, tray.Items.Labels) == TrayStatus.Active;
            }
            if (TryGetWindow("main", out var main)) main.RestoreDeferredPlacementVisibility();
            if (Assets.DevelopmentRoot is { } path && Assets.DevServer is null) Watch(path);
            using var stopping = services.GetRequiredService<IHostApplicationLifetime>().ApplicationStopping.Register(ForceQuit);
            if (builder.Definitions.Count == 0 || macActivationProhibited) AcknowledgeUpdate();
            if (Updater is { } updater && builder.UpdateCheckInterval is { } interval)
                Retire(CheckForUpdatesPeriodicallyAsync(updater, interval, stopped.Token));
            if (usesHotkeyPortal && builder.Shortcuts.Count > 0) Retire(RegisterStartupPortalShortcutsAsync());
            Native.sp_run();
        }
        catch (DllNotFoundException ex)
        {
            throw new InvalidOperationException("Missing the Sharpite native adapter or its runtime dependencies for " +
                RuntimeInformation.RuntimeIdentifier + ".", ex);
        }
        finally
        {
            watcher?.Dispose();
            reload?.Dispose();
            if (running && !quitting)
            {
                quitting = true;
                ClearShortcuts();
                Native.sp_quit();
            }
            Notifications.Shutdown();
            if (running && Native.Windows) WindowsHost.Shutdown();
            running = false;
            CancelAssetRequests();
            StopWork();
            Chromium?.Dispose();
            foreach (var window in windows.Values.ToArray())
            {
                window.StopObservingCooperativeNativeOwner();
                window.EndDocument();
            }
            windows.Clear();
            Interlocked.Exchange(ref current, null);
            Interlocked.Exchange(ref localhost, null)?.Dispose();
        }
    }

    private void Watch(string path)
    {
        reload = new Timer(_ => Post(() =>
        {
            foreach (var window in windows.Values.Where(w => w.Options.Remote is null)) window.Reload();
        }));
        watcher = new FileSystemWatcher(path) { IncludeSubdirectories = true };
        void OnChange(object sender, FileSystemEventArgs e)
        {
            if (Path.GetExtension(e.FullPath) is ".razor" or ".cs") return;
            try { reload.Change(120, Timeout.Infinite); }
            catch (ObjectDisposedException) { }
        }
        watcher.Created += OnChange;
        watcher.Changed += OnChange;
        watcher.Renamed += OnChange;
        watcher.Deleted += OnChange;
        watcher.EnableRaisingEvents = true;
    }

    /// <summary>Posts a request to stop the host and close its windows.</summary>
    public void Quit() => Post(() => QuitOnUiThread(forced: false));

    internal void ForceQuit() => Post(() => QuitOnUiThread(forced: true));

    private void QuitOnUiThread(bool forced, int? exitCode = null)
    {
        if (quitting) return;
        if (!AcceptQuit(forced)) return;
        if (exitCode is { } code) requestedExitCode = code;
        CompleteDeferredQuit();
    }

    internal void CompleteDeferredQuit()
    {
        if (!QuitApproved || quitting || Chromium?.DeferQuit() == true) return;
        quitting = true;
        CancelAssetRequests();
        StopWork();
        foreach (var window in windows.Values) window.PersistOnClose();
        ClearShortcuts();
        Native.sp_quit();
    }

    /// <summary>Requests graceful shutdown with a process exit code.</summary>
    /// <param name="code">The exit code. Use values from 0 to 255 for portable results.</param>
    /// <remarks>After <see cref="Run"/> returns, an accepted exit request sets <see cref="Environment.ExitCode"/>.
    /// If the entry point returns an integer, return that property after disposing the app.
    /// The first accepted exit or restart request takes precedence.</remarks>
    public void Exit(int code = 0) => Dispatch(() => RequestExit(code));

    internal void RequestExit(int code)
    {
        if (quitting || restart is not null || requestedExitCode.HasValue) return;
        Post(() =>
        {
            if (restart is null && !requestedExitCode.HasValue) QuitOnUiThread(forced: false, exitCode: code);
        });
    }

    private void StopWork()
    {
        if (!stopped.IsCancellationRequested) Retire(CancelWorkAsync());
    }

    private async Task CancelWorkAsync()
    {
        try { await stopped.CancelAsync().ConfigureAwait(false); }
        catch (AggregateException ex) { Report(new("shutdown", ex.Message, Exception: ex)); }
    }

    internal void Ready(Window window)
    {
        if (window.Options.IsUpdateWindow) return;
        if (window.Name == "main") ActivationReady();
        WindowReady?.Invoke(window);
        AcknowledgeUpdate();
    }

    private void AcknowledgeUpdate()
    {
        if (Interlocked.Exchange(ref updateReadyPipe, null) is not { } pipeName) return;
        try { UpdateReadiness.Acknowledge(pipeName, Info); }
        catch (Exception ex) when (ex is IOException or TimeoutException or UnauthorizedAccessException)
        {
            Report(new("update", ex.Message, Exception: ex));
        }
    }
    internal void Retire(Task disposal)
    {
        if (!disposal.IsCompletedSuccessfully) disposals.Add(disposal);
        disposals.RemoveAll(task => task.IsCompletedSuccessfully);
    }

    /// <summary>Asynchronously disposes retired document scopes, assets, and the root service provider.</summary>
    /// <returns>A task representing disposal.</returns>
    public async ValueTask DisposeAsync()
    {
        var cleanup = cleanupTask ??= CleanupAsync();
        if (builder.ShutdownLimit != Timeout.InfiniteTimeSpan && !cleanup.IsCompleted)
        {
            using var timeout = new CancellationTokenSource();
            var delay = Task.Delay(builder.ShutdownLimit, timeout.Token);
            if (await Task.WhenAny(cleanup, delay).ConfigureAwait(false) != cleanup)
            {
                Report(new("shutdown", "Timed out waiting for background work. Cleanup is still pending."));
                _ = ObserveCleanupAsync(cleanup);
                return;
            }
            await timeout.CancelAsync().ConfigureAwait(false);
        }
        await cleanup.ConfigureAwait(false);
    }

    private async Task ObserveCleanupAsync(Task cleanup)
    {
        try { await cleanup.ConfigureAwait(false); }
        catch (Exception ex) { Report(new("shutdown", ex.Message, Exception: ex)); }
    }

    private async Task CleanupAsync()
    {
        StopWork();
        try
        {
            await using var provider = (IAsyncDisposable)host;
            using var lifetime = stopped;
            using var store = assets;
            await Task.WhenAll(disposals).ConfigureAwait(false);
        }
        finally
        {
            CloseStores();
            RunPostShutdownCallbacks();
        }
    }
    /// <summary>Disposes retired document scopes, assets, and the root service provider.</summary>
    public void Dispose() => DisposeAsync().AsTask().GetAwaiter().GetResult();
}
