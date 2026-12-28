using Foundation;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using UIKit;

namespace Sharpite.iOS;

/// <summary>Hosts a packaged Sharpite frontend in an iOS scene's system WebView.</summary>
public abstract class SharpiteViewController : UIViewController
{
    private readonly CancellationTokenSource stopping = new();
    private IHost? host;
    private EmbeddedWebView? session;
    private IosWebView? webView;
    private IosBiometrics? biometrics;
    private IosGeolocation? geolocation;
    private IosHaptics? haptics;
    private IosMobileOpener? opener;
    private Task startup = Task.CompletedTask;
    private Task? shutdown;

    /// <summary>Configures dependency injection, hosted services and generated binding exports for this scene.</summary>
    /// <param name="builder">The scene's application builder.</param>
    protected abstract void ConfigureSharpite(SharpiteBuilder builder);

    /// <summary>Registers native clipboard text operations for the active scene.</summary>
    /// <param name="builder">The scene's application builder.</param>
    /// <param name="access">The clipboard operations available to the registered service.</param>
    /// <remarks>Call <c>builder.Expose&lt;IMobileClipboard&gt;()</c> to expose this service to the local frontend.</remarks>
    protected void AddClipboard(SharpiteBuilder builder, MobileClipboardAccess access)
    {
        ArgumentNullException.ThrowIfNull(builder);
        builder.Services.AddSingleton<IMobileClipboard>(new IosClipboard(this, access));
    }

    /// <summary>Registers native haptic feedback for the foreground scene.</summary>
    /// <param name="builder">The scene's application builder.</param>
    /// <param name="access">The haptic operations available to the registered service.</param>
    /// <remarks>Call <c>builder.Expose&lt;IHaptics&gt;()</c> to expose this service to the local frontend.</remarks>
    protected void AddHaptics(SharpiteBuilder builder, HapticAccess access)
    {
        ArgumentNullException.ThrowIfNull(builder);
        if (haptics is not null) throw new InvalidOperationException("Haptics are already registered for this scene.");
        haptics = new IosHaptics(RunHapticsAsync, access);
        builder.Services.AddSingleton<IHaptics>(haptics);
    }

    /// <summary>Registers native operating system details for this scene.</summary>
    /// <param name="builder">The scene's application builder.</param>
    /// <param name="access">The operating system details available to the registered service.</param>
    /// <remarks>Call <c>builder.Expose&lt;IMobileOsInfo&gt;()</c> to expose this service to the local frontend.</remarks>
    protected void AddOsInfo(SharpiteBuilder builder, MobileOsInfoAccess access)
    {
        ArgumentNullException.ThrowIfNull(builder);
        builder.Services.AddSingleton<IMobileOsInfo>(new MobileOsInfo(access, "ios", Environment.OSVersion.Version.ToString()));
    }

    /// <summary>Registers native biometric authentication for the active scene.</summary>
    /// <param name="builder">The scene's application builder.</param>
    /// <param name="access">The biometric operations available to the registered service.</param>
    /// <remarks>Set <c>NSFaceIDUsageDescription</c> in the app manifest to use Face ID.
    /// Call <c>builder.Expose&lt;IBiometrics&gt;()</c> to expose the service to the local frontend.</remarks>
    protected void AddBiometrics(SharpiteBuilder builder, BiometricAccess access)
    {
        ArgumentNullException.ThrowIfNull(builder);
        if (biometrics is not null) throw new InvalidOperationException("Biometrics is already registered for this scene.");
        biometrics = new IosBiometrics(this, access);
        builder.Services.AddSingleton<IBiometrics>(biometrics);
    }

    /// <summary>Registers native foreground geolocation for this scene.</summary>
    /// <param name="builder">The scene's application builder.</param>
    /// <param name="access">The location operations available to the registered service.</param>
    /// <remarks>Declare <c>NSLocationWhenInUseUsageDescription</c> in the app manifest to show the system prompt.
    /// Call <c>builder.Expose&lt;IMobileGeolocation&gt;()</c> to expose this service to the local frontend.</remarks>
    protected void AddGeolocation(SharpiteBuilder builder, GeolocationAccess access)
    {
        ArgumentNullException.ThrowIfNull(builder);
        if (geolocation is not null) throw new InvalidOperationException("Geolocation is already registered for this scene.");
        geolocation = new IosGeolocation(this, access);
        builder.Services.AddSingleton<IMobileGeolocation>(geolocation);
    }

    /// <summary>Registers foreground system URL handoff for this scene.</summary>
    /// <param name="builder">The scene's application builder.</param>
    /// <param name="configure">The URL and presentation grants for the opener service.</param>
    /// <remarks>Call <c>builder.Expose&lt;IMobileOpener&gt;()</c> to expose this service to the local frontend.
    /// In-app web URLs are presented in an isolated system browser.</remarks>
    protected void AddOpener(SharpiteBuilder builder, Action<MobileOpenerOptions> configure)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(configure);
        if (opener is not null) throw new InvalidOperationException("The URL opener is already configured for this scene.");
        var options = new MobileOpenerOptions();
        configure(options);
        opener = new IosMobileOpener(this, options);
        builder.Services.AddSingleton<IMobileOpener>(opener);
    }

    /// <summary>Gets the scene's root service provider after creation.</summary>
    protected IServiceProvider Services => host?.Services ?? throw new InvalidOperationException("The scene host is unavailable.");

    /// <inheritdoc />
    public override void ViewDidLoad()
    {
        base.ViewDidLoad();
        if (shutdown is not null || host is not null) return;
        try
        {
            var builder = new SharpiteBuilder([], Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData));
            ConfigureSharpite(builder);
            var app = host = builder.BuildHost();
            var bridge = session = new(AssetStore.LoadEmbedded(GetType().Assembly), app.Services, builder.Exports,
                BeginInvokeOnMainThread, IosWebView.Origin);
            var browser = webView = new IosWebView(bridge, ShowWebViewError);
            View = browser.View;
            startup = StartAsync(app, browser, stopping.Token);
        }
        catch (Exception error) { ShowStartupError(error); }
    }

    /// <summary>Retires the page and stops the scene's managed host.</summary>
    /// <remarks>Call on the main thread when the scene disconnects. Create a new controller when it reconnects.</remarks>
    public Task StopAsync()
    {
        if (!NSThread.IsMain) throw new InvalidOperationException("Stop the Sharpite scene on the main thread.");
        return shutdown ??= StopCoreAsync();
    }

    /// <summary>Emits an event to the connected document on the main thread.</summary>
    /// <typeparam name="T">Generated event payload type.</typeparam>
    /// <param name="payload">Event data.</param>
    protected Task EmitAsync<T>(T payload) where T : IEvent => OnMainThread(() =>
    {
        session?.Document?.Emit(payload);
        return Task.FromResult(true);
    });

    /// <summary>Requests a typed response from the connected document.</summary>
    /// <typeparam name="TResult">The frontend response type.</typeparam>
    /// <param name="request">Generated request payload.</param>
    /// <param name="cancellationToken">Cancels the pending request.</param>
    /// <param name="timeout">Maximum wait, which defaults to 30 seconds.</param>
    protected Task<TResult> RequestAsync<TResult>(IRequest<TResult> request,
        CancellationToken cancellationToken = default, TimeSpan? timeout = null) =>
        OnMainThread(() => (session?.Document ?? throw new InvalidOperationException("No connected document."))
            .RequestAsync(request, timeout ?? TimeSpan.FromSeconds(30), cancellationToken));

    private async Task StartAsync(IHost app, IosWebView browser, CancellationToken token)
    {
        try
        {
            await app.StartAsync(token).ConfigureAwait(false);
            BeginInvokeOnMainThread(() =>
            {
                if (token.IsCancellationRequested || webView != browser) return;
                using var url = new NSUrl(IosWebView.Origin.AbsoluteUri);
                using var request = new NSUrlRequest(url);
                browser.View.LoadRequest(request);
            });
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception error)
        {
            BeginInvokeOnMainThread(() => { if (!token.IsCancellationRequested) ShowStartupError(error); });
        }
    }

    private Task<T> OnMainThread<T>(Func<Task<T>> work)
    {
        var result = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        BeginInvokeOnMainThread(async () =>
        {
            try { result.TrySetResult(await work().ConfigureAwait(false)); }
            catch (OperationCanceledException error) { result.TrySetCanceled(error.CancellationToken); }
            catch (Exception error) { result.TrySetException(error); }
        });
        return result.Task;
    }

    internal Task<T> RunClipboardAsync<T>(Func<T> work) => OnMainThread(() =>
    {
        if (stopping.IsCancellationRequested ||
            webView?.View.Window?.WindowScene?.ActivationState != UISceneActivationState.ForegroundActive)
            throw new MobileClipboardUnavailableException();
        return Task.FromResult(work());
    });

    internal Task<T> RunGeolocationAsync<T>(Func<UIWindowScene?, T> work) => OnMainThread(() =>
        Task.FromResult(work(stopping.IsCancellationRequested ? null : webView?.View.Window?.WindowScene)));

    internal Task<T> RunBiometricsAsync<T>(Func<UIWindowScene?, T> work) => OnMainThread(() =>
        Task.FromResult(work(stopping.IsCancellationRequested ? null : webView?.View.Window?.WindowScene)));

    private Task<bool> RunHapticsAsync(Func<UIView?, bool> work) => OnMainThread(() =>
        Task.FromResult(work(stopping.IsCancellationRequested ? null : webView?.View)));

    internal Task<bool> RunOpenerAsync(Func<UIWindowScene, Task<bool>> work, CancellationToken cancellationToken) => OnMainThread(() =>
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (stopping.IsCancellationRequested || webView?.View.Window?.WindowScene is not
            { ActivationState: UISceneActivationState.ForegroundActive } scene)
            throw new MobileOpenerUnavailableException();
        return work(scene);
    });

    private void ReplaceWebView(UIView replacement)
    {
        biometrics?.Stop();
        geolocation?.Stop();
        haptics?.Stop();
        opener?.Stop();
        var browser = webView;
        webView = null;
        browser?.Close();
        View = replacement;
        if (browser is not null)
        {
            browser.View.Dispose();
            browser.Dispose();
        }
    }

    private void ShowStartupError(Exception error)
    {
        Console.Error.WriteLine(error);
        ShowWebViewError("Sharpite could not start this app.");
    }

    private void ShowWebViewError(string message) => ReplaceWebView(new UILabel
    {
        Text = message,
        Lines = 0,
        TextAlignment = UITextAlignment.Center,
        BackgroundColor = UIColor.SystemBackground,
        TextColor = UIColor.Label
    });

    private async Task StopCoreAsync()
    {
        var cancellation = stopping.CancelAsync();
        if (webView is not null) ReplaceWebView(new UIView());
        try
        {
            try { await Task.WhenAll(startup, cancellation).ConfigureAwait(false); }
            finally { if (session is { } bridge) await bridge.DisposeAsync().ConfigureAwait(false); }
        }
        finally
        {
            try
            {
                if (host is { } app)
                {
                    try { await app.StopAsync().ConfigureAwait(false); }
                    finally
                    {
                        if (app is IAsyncDisposable asyncApp) await asyncApp.DisposeAsync().ConfigureAwait(false);
                        else app.Dispose();
                    }
                }
            }
            finally { stopping.Dispose(); }
        }
    }
}
