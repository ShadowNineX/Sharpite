using System.Collections.Concurrent;
using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Runtime.ExceptionServices;
using System.Text;
using Microsoft.Extensions.DependencyInjection;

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
    private readonly ServiceProvider services;
    private readonly SharpiteBuilder builder;
    private readonly List<Task> disposals = [];
    private int uiThread = Environment.CurrentManagedThreadId;
    private AssetStore? assets;
    private FileSystemWatcher? watcher;
    private Timer? reload;
    private bool trayActive, quitting;
    private volatile bool running;
    private int nextWindow;

    /// <summary>Creates a builder for a desktop app.</summary>
    /// <param name="args">Application arguments, reserved for future configuration.</param>
    /// <returns>A new builder.</returns>
    public static SharpiteBuilder CreateBuilder(string[]? args = null) => new();
    /// <summary>Gets the root service provider. Resolve scoped services from a scope rather than this provider.</summary>
    public IServiceProvider Services => services;
    /// <summary>Gets the open main window.</summary>
    public Window MainWindow => GetWindow("main");
    /// <summary>Finds an open window by name.</summary>
    /// <param name="name">Window name.</param>
    /// <returns>The open window.</returns>
    /// <exception cref="InvalidOperationException">No open window has that name.</exception>
    public Window GetWindow(string name) => TryGetWindow(name, out var window) ? window
        : throw new InvalidOperationException($"No open window named '{name}'.");
    /// <summary>Looks up a window that may already have closed.</summary>
    /// <param name="name">Window name.</param>
    /// <param name="window">The open window, or <see langword="null"/> when it is absent.</param>
    /// <returns>Whether a window with that name is open.</returns>
    public bool TryGetWindow(string name, [NotNullWhen(true)] out Window? window)
    {
        window = windows.Values.FirstOrDefault(w => w.Name == name);
        return window is not null;
    }
    /// <summary>Occurs when a window finishes navigating to its current document.</summary>
    public event Action<Window>? WindowReady;
    internal AssetStore Assets => assets ?? throw new InvalidOperationException("The app has not started.");
    internal IReadOnlySet<Type> Exports => builder.Exports;
    internal bool IsUiThread => Environment.CurrentManagedThreadId == uiThread;

    internal SharpiteApp(SharpiteBuilder builder)
    {
        this.builder = builder;
        builder.Services.AddSingleton(this);
        services = builder.Services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
    }

    /// <summary>Starts the desktop host and blocks until its event loop exits.</summary>
    /// <remarks>Call on the thread that built the app. On Windows, the host starts an STA thread if needed. Dispose the app after this method returns.</remarks>
    /// <exception cref="InvalidOperationException">The host cannot start or the call is made from the wrong thread.</exception>
    /// <example><code>using var app = builder.Build();
    /// app.Run();</code></example>
    public void Run()
    {
        if (!IsUiThread) throw new InvalidOperationException("Start the app on its creating thread.");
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

    private unsafe void RunDesktop()
    {
        if (Interlocked.CompareExchange(ref current, this, null) is not null)
            throw new InvalidOperationException("Only one desktop host may run per process.");
        try
        {
            assets = AssetStore.Load();
            if (Native.sp_init(&OnEvent, &OnAsset) == 0)
                throw new InvalidOperationException("Could not start the native desktop host. Check the display and webview prerequisites.");
            running = true;
            SetAppIcon();
            foreach (var options in builder.Definitions.Values) Create(options);
            if (builder.Tray is { } tray)
                trayActive = Native.sp_tray(tray.Tip, tray.IconPath, tray.Items.Labels) != 0;
            if (Assets.DevelopmentRoot is { } path && Assets.DevServer is null) Watch(path);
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
            if (running && !quitting) Native.sp_quit();
            running = false;
            stopped.Cancel();
            foreach (var window in windows.Values.ToArray()) window.EndDocument();
            windows.Clear();
            Interlocked.Exchange(ref current, null);
        }
    }

    private static unsafe void SetAppIcon()
    {
        if (OperatingSystem.IsWindows())
        {
            // With UseAppHost=false the icon belongs to the entry DLL.
            Native.sp_app_icon(Environment.GetCommandLineArgs()[0], null, 0);
            return;
        }

        using var icon = Assembly.GetEntryAssembly()!.GetManifestResourceStream("Sharpite.Icon");
        if (icon is null) return;
        var image = new byte[checked((int)icon.Length)];
        icon.ReadExactly(image);
        fixed (byte* bytes = image) Native.sp_app_icon(null, bytes, image.Length);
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

    /// <summary>Opens a named window while the event loop is running.</summary>
    /// <param name="name">Unique name of the new window.</param>
    /// <param name="configure">Initial window configuration.</param>
    /// <returns>The new window.</returns>
    /// <exception cref="InvalidOperationException">The app is not running or the caller is not on the UI thread.</exception>
    /// <exception cref="ArgumentException">A window with the same name is already open.</exception>
    public Window OpenWindow(string name, Action<WindowOptions> configure)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        if (!IsUiThread || !running || quitting) throw new InvalidOperationException("Open windows on the running UI thread via Dispatch.");
        if (windows.Values.Any(w => w.Name == name)) throw new ArgumentException("Window already open.", nameof(name));
        var options = new WindowOptions(name);
        configure(options);
        return Create(options);
    }

    private Window Create(WindowOptions options) =>
        Create(options, static window => window.Create(), Native.sp_menu, Native.sp_close);

    internal Window Create(WindowOptions options, Action<Window> open, Func<int, string, int> attachMenu, Action<int> close)
    {
        var window = new Window(this, ++nextWindow, options, builder.ComponentFactory, assets?.DevServer);
        // Creation can call back into the host synchronously.
        windows[window.Id] = window;
        var opened = false;
        try
        {
            open(window);
            opened = true;
            if (options.Items is { } menu && attachMenu(window.Id, menu.Labels) == 0)
                throw new InvalidOperationException("Could not attach the window menu.");
            window.ApplyOptions();
            return window;
        }
        catch
        {
            if (windows.TryRemove(window.Id, out _))
            {
                window.EndDocument();
                if (opened) close(window.Id);
            }
            throw;
        }
    }

    /// <summary>Runs an action on the UI thread, immediately when already on it or by posting it otherwise.</summary>
    /// <param name="action">Work to perform on the UI thread.</param>
    /// <remarks>Posted work is not run after the event loop has stopped.</remarks>
    public void Dispatch(Action action)
    {
        if (IsUiThread && running) action();
        else Post(action);
    }

    internal void Post(Action action)
    {
        if (!running) return;
        queue.Enqueue(action);
        Native.sp_wake();
    }

    /// <summary>Emits an event to all open windows whose documents are subscribed and permitted to receive it.</summary>
    /// <typeparam name="T">Generated event payload type.</typeparam>
    /// <param name="payload">Event data.</param>
    /// <returns>A task that completes after dispatching the event to the windows.</returns>
    public Task BroadcastAsync<T>(T payload) where T : IEvent =>
        DispatchAsync(() => { foreach (var window in windows.Values) window.Emit(payload); });

    internal Task DispatchAsync(Action action)
    {
        if (!running) return Task.FromException(new InvalidOperationException("App is not running."));
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Dispatch(() =>
        {
            try { action(); done.TrySetResult(); }
            catch (Exception e) { done.TrySetException(e); }
        });
        // A quit can win the race between queuing this work and pumping it.
        // Do not leave an exported service waiting on a stopped event loop.
        return done.Task.WaitAsync(stopped.Token);
    }

    internal async Task<T> OnUiAsync<T>(Func<T> read)
    {
        T value = default!;
        await DispatchAsync(() => value = read()).ConfigureAwait(false);
        return value;
    }

    /// <summary>Requests a desktop notification.</summary>
    /// <param name="title">Notification title.</param>
    /// <param name="message">Notification body.</param>
    /// <remarks>Use <see cref="NotifyAsync"/> to check the submission result.</remarks>
    public void Notify(string title, string message) => Dispatch(() => SubmitNotification(title, message));

    /// <summary>Submits a notification on the UI thread and reports the desktop host's response.</summary>
    /// <param name="title">Notification title.</param>
    /// <param name="message">Notification body.</param>
    /// <returns>The submission result. A successful submission does not guarantee a visible banner.</returns>
    public Task<NotificationResult> NotifyAsync(string title, string message) =>
        OnUiAsync(() => SubmitNotification(title, message));

    internal NotificationResult SubmitNotification(string title, string message) =>
        OperatingSystem.IsWindows() && !trayActive ? NotificationResult.Unavailable : Native.sp_notify(title, message);

    /// <summary>Posts a request to stop the host and close its windows.</summary>
    public void Quit() => Post(() =>
    {
        if (quitting) return;
        quitting = true;
        Native.sp_quit();
    });

    internal void Ready(Window window) => WindowReady?.Invoke(window);
    internal void Retire(Task disposal)
    {
        if (!disposal.IsCompletedSuccessfully) disposals.Add(disposal);
        disposals.RemoveAll(task => task.IsCompletedSuccessfully);
    }

    private int HandleEvent(int id, int kind, string value, string source)
    {
        if (kind == 1)
        {
            while (running && !quitting && queue.TryDequeue(out var work))
            {
                try { work(); }
                catch (Exception ex) { Console.Error.WriteLine($"Sharpite UI callback failed: {ex}"); }
            }
            return 0;
        }
        if (kind == 10)
        {
            trayActive = builder.Tray is not null;
            return 0;
        }
        if (kind == 9)
        {
            trayActive = false;
            windows.Values.FirstOrDefault(w => w.Name == "main")?.Show();
            return 0;
        }
        if (kind == 7 && int.TryParse(value, out var index))
        {
            var menu = id == 0 ? builder.Tray?.Items : windows.GetValueOrDefault(id)?.Options.Items;
            Post(() => menu?.Click(index, this));
            return 0;
        }
        if (!windows.TryGetValue(id, out var window)) return kind == 2 ? 1 : 0;
        switch (kind)
        {
            case 2: return window.CanNavigate(value) ? 0 : 1;
            case 11: window.Committed(value); break;
            case 14: window.MaximizeHover(value); break;
            case 15: window.QueueStateChange(); break;
            case 12 or 13:
                Console.Error.WriteLine($"Sharpite ({window.Name}): {value}");
                window.NavigationFailed(provisional: kind == 13);
                if (window.LoadFailed) Post(() => { if (window.LoadFailed) Native.sp_close(id); });
                break;
            case 3: window.Loaded(value); break;
            case 4: window.Receive(value, source); break;
            case 5:
                if (!quitting && !window.LoadFailed && window.CancelClose()) return 1;
                if (!quitting && !window.LoadFailed && window.Name == "main" && trayActive && builder.Tray!.CloseToTray)
                {
                    window.Hide();
                    return 1;
                }
                break;
            case 6:
                windows.TryRemove(id, out _);
                window.EndDocument();
                try { window.RaiseClosed(); }
                finally
                {
                    if (windows.IsEmpty && !quitting)
                    {
                        if (window.LoadFailed) Environment.ExitCode = 1;
                        Quit();
                    }
                }
                break;
            case 8:
                window.EndDocument();
                Console.Error.WriteLine($"Sharpite ({window.Name}): {value}");
                Environment.ExitCode = 1;
                Quit();
                break;
        }
        return 0;
    }

    [UnmanagedCallersOnly]
    private static unsafe int OnEvent(int id, int kind, byte* value, byte* source)
    {
        try
        {
            return current!.HandleEvent(id, kind, Marshal.PtrToStringUTF8((nint)value) ?? "",
                Marshal.PtrToStringUTF8((nint)source) ?? "");
        }
        catch (Exception error)
        {
            Console.Error.WriteLine($"Sharpite callback {kind} failed: {error}");
            return kind == 2 ? 1 : 0;
        }
    }

    [UnmanagedCallersOnly]
    private static unsafe void OnAsset(int id, byte* url, nint context,
        delegate* unmanaged<nint, int, byte*, byte*, int, void> reply)
    {
        var result = Asset.Missing;
        try
        {
            if (current!.windows.TryGetValue(id, out var window) &&
                Uri.TryCreate(Marshal.PtrToStringUTF8((nint)url), UriKind.Absolute, out var uri))
                result = window.Serve(uri);
        }
        catch (Exception error) { Console.Error.WriteLine($"Sharpite asset failed: {error.Message}"); }
        fixed (byte* mime = Encoding.UTF8.GetBytes(result.Mime + "\0"))
        fixed (byte* bytes = result.Bytes)
            reply(context, result.Status, mime, bytes, result.Bytes.Length);
    }

    /// <summary>Asynchronously disposes retired document scopes, assets, and the root service provider.</summary>
    /// <returns>A task representing disposal.</returns>
    public async ValueTask DisposeAsync()
    {
        await using var provider = services.ConfigureAwait(false);
        using var lifetime = stopped;
        using var store = assets;
        await Task.WhenAll(disposals).ConfigureAwait(false);
    }
    /// <summary>Disposes retired document scopes, assets, and the root service provider.</summary>
    public void Dispose() => DisposeAsync().AsTask().GetAwaiter().GetResult();
}
