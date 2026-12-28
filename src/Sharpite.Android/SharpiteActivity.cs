using Android.App;
using Android.Content.PM;
using Android.Webkit;
using Android.Widget;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using AndroidIntent = Android.Content.Intent;

namespace Sharpite.Android;

/// <summary>Hosts a packaged Sharpite frontend in an Android system WebView.</summary>
public abstract class SharpiteActivity : Activity
{
    private const string LaunchLinkKey = "Sharpite.DeepLink.Launch";
    private const string CurrentLinkKey = "Sharpite.DeepLink.Current";
    private const string LinkSequenceKey = "Sharpite.DeepLink.Sequence";
    private readonly CancellationTokenSource stopping = new();
    private IHost? host;
    private EmbeddedWebView? session;
    private AndroidWebViewClient? client;
    private WebView? webView;
    private Task startup = Task.CompletedTask;
    private bool resumed;
    private AndroidBiometrics? biometrics;
    private AndroidGeolocation? geolocation;
    private MobileDeepLinks? deepLinks;
    private AndroidMobileOpener? opener;
    private string? launchLink;

    /// <summary>Configures dependency injection, hosted services, and exported C# bindings.</summary>
    /// <param name="builder">The activity's application builder.</param>
    protected abstract void ConfigureSharpite(SharpiteBuilder builder);

    /// <summary>Registers native haptics for this activity with individual operation grants.</summary>
    /// <param name="builder">The activity's application builder.</param>
    /// <param name="access">The haptic operations the registered service can perform.</param>
    /// <remarks>Call <c>builder.Expose&lt;IHaptics&gt;()</c> in the app to generate and enable the local frontend binding.</remarks>
    protected void AddHaptics(SharpiteBuilder builder, HapticAccess access)
    {
        ArgumentNullException.ThrowIfNull(builder);
        if ((access & ~HapticAccess.All) != 0) throw new ArgumentOutOfRangeException(nameof(access));
        builder.Services.AddSingleton<IHaptics>(new AndroidHaptics(this, access));
    }

    /// <summary>Registers native biometric operations for this activity.</summary>
    /// <param name="builder">The activity's application builder.</param>
    /// <param name="access">The biometric operations available to the registered service.</param>
    /// <remarks>Declare <c>android.permission.USE_BIOMETRIC</c> in the app manifest and call
    /// <c>builder.Expose&lt;IBiometrics&gt;()</c> to expose this service to the local frontend.</remarks>
    protected void AddBiometrics(SharpiteBuilder builder, BiometricAccess access)
    {
        ArgumentNullException.ThrowIfNull(builder);
        if (biometrics is not null) throw new InvalidOperationException("Biometrics are already registered for this activity.");
        biometrics = new AndroidBiometrics(this, access);
        builder.Services.AddSingleton<IBiometrics>(biometrics);
    }

    /// <summary>Registers native clipboard text operations for the focused activity.</summary>
    /// <param name="builder">The activity's application builder.</param>
    /// <param name="access">The clipboard operations available to the registered service.</param>
    /// <remarks>Call <c>builder.Expose&lt;IMobileClipboard&gt;()</c> to expose this service to the local frontend.</remarks>
    protected void AddClipboard(SharpiteBuilder builder, MobileClipboardAccess access)
    {
        ArgumentNullException.ThrowIfNull(builder);
        builder.Services.AddSingleton<IMobileClipboard>(new AndroidClipboard(this, access));
    }

    /// <summary>Registers native operating system details for this activity.</summary>
    /// <param name="builder">The activity's application builder.</param>
    /// <param name="access">The operating system details available to the registered service.</param>
    /// <remarks>Call <c>builder.Expose&lt;IMobileOsInfo&gt;()</c> to expose this service to the local frontend.</remarks>
    protected void AddOsInfo(SharpiteBuilder builder, MobileOsInfoAccess access)
    {
        ArgumentNullException.ThrowIfNull(builder);
        builder.Services.AddSingleton<IMobileOsInfo>(new MobileOsInfo(access, "android", global::Android.OS.Build.VERSION.Release));
    }

    /// <summary>Registers native location operations for this foreground activity.</summary>
    /// <param name="builder">The activity's application builder.</param>
    /// <param name="access">The location operations available to the registered service.</param>
    /// <remarks>Declare the Android foreground location permissions used by the app and call
    /// <c>builder.Expose&lt;IMobileGeolocation&gt;()</c> to expose this service to the local frontend.
    /// Location reserves Android permission request code <c>0x5347</c>. When overriding permission
    /// results, forward them to this activity's base implementation.</remarks>
    protected void AddGeolocation(SharpiteBuilder builder, GeolocationAccess access)
    {
        ArgumentNullException.ThrowIfNull(builder);
        if (geolocation is not null) throw new InvalidOperationException("Geolocation is already registered for this activity.");
        geolocation = new AndroidGeolocation(this, access);
        builder.Services.AddSingleton<IMobileGeolocation>(geolocation);
    }

    /// <summary>Registers a URL policy and the deep-link service for this activity.</summary>
    /// <param name="builder">The activity's application builder.</param>
    /// <param name="configure">The custom schemes and web URLs the activity can accept.</param>
    /// <remarks>Declare matching Android intent filters. Expose <see cref="IMobileDeepLinks"/> for frontend reads,
    /// and include <c>[assembly: JsEvent&lt;MobileDeepLinkOpened&gt;]</c> for frontend events.</remarks>
    protected void AddDeepLinks(SharpiteBuilder builder, Action<MobileDeepLinkOptions> configure)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(configure);
        if (deepLinks is not null) throw new InvalidOperationException("Deep links have already been configured for this activity.");
        var options = new MobileDeepLinkOptions();
        configure(options);
        deepLinks = new(options);
        builder.Services.AddSingleton<IMobileDeepLinks>(deepLinks);
    }

    /// <summary>Registers foreground system URL handoff for this activity.</summary>
    /// <param name="builder">The activity's application builder.</param>
    /// <param name="configure">The URL and presentation grants for the opener service.</param>
    /// <remarks>Call <c>builder.Expose&lt;IMobileOpener&gt;()</c> to expose this service to the local frontend.
    /// In-app browsing requires a visible browser with a Custom Tabs service.</remarks>
    protected void AddOpener(SharpiteBuilder builder, Action<MobileOpenerOptions> configure)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(configure);
        if (opener is not null) throw new InvalidOperationException("The URL opener is already configured for this activity.");
        var options = new MobileOpenerOptions();
        configure(options);
        opener = new AndroidMobileOpener(this, options);
        builder.Services.AddSingleton<IMobileOpener>(opener);
    }

    /// <summary>Gets the activity host's root service provider after creation.</summary>
    protected IServiceProvider Services => host?.Services ?? throw new InvalidOperationException("The activity host is unavailable.");

    /// <inheritdoc />
    protected override void OnCreate(global::Android.OS.Bundle? savedInstanceState)
    {
        base.OnCreate(savedInstanceState);
        try
        {
            var builder = new SharpiteBuilder([], FilesDir?.AbsolutePath);
            ConfigureSharpite(builder);
            if (deepLinks is { } links)
            {
                launchLink = links.Match(ViewUrl(Intent));
                if (savedInstanceState is not null && savedInstanceState.GetString(LaunchLinkKey) == launchLink)
                    links.Restore(savedInstanceState.GetString(CurrentLinkKey), savedInstanceState.GetInt(LinkSequenceKey));
                else links.Accept(launchLink);
            }
            var app = host = builder.BuildHost();
            var bridge = session = new(AssetStore.LoadEmbedded(GetType().Assembly), app.Services, builder.Exports, RunOnUiThread);
            var view = webView = new(this);
            view.Settings.JavaScriptEnabled = true;
            view.Settings.DomStorageEnabled = true;
            view.Settings.AllowFileAccess = false;
            view.Settings.AllowContentAccess = false;
            view.Settings.MixedContentMode = MixedContentHandling.NeverAllow;
            view.Settings.SetSupportMultipleWindows(false);
            client = new(bridge, ShowWebViewError);
            view.SetWebViewClient(client);
            SetContentView(view);
            startup = StartAsync(app, view, stopping.Token);
        }
        catch (Exception error) { ShowStartupError(error); }
    }

    /// <inheritdoc />
    protected override void OnNewIntent(AndroidIntent? intent)
    {
        base.OnNewIntent(intent);
        if (stopping.IsCancellationRequested || deepLinks is not { } links || links.Accept(ViewUrl(intent)) is not { } link)
            return;
        if (GeneratedBindings.HasEvent(typeof(MobileDeepLinkOpened))) session?.Document?.Emit(link);
        links.Notify(link);
    }

    /// <inheritdoc />
    protected override void OnSaveInstanceState(global::Android.OS.Bundle outState)
    {
        base.OnSaveInstanceState(outState);
        if (deepLinks?.GetCurrent() is not { } link) return;
        outState.PutString(LaunchLinkKey, launchLink);
        outState.PutString(CurrentLinkKey, link.Url);
        outState.PutInt(LinkSequenceKey, link.Sequence);
    }

    private static string? ViewUrl(AndroidIntent? intent) => intent?.Action == AndroidIntent.ActionView
        ? intent.Data?.ToString() : null;

    private async Task StartAsync(IHost app, WebView view, CancellationToken token)
    {
        try
        {
            await app.StartAsync(token).ConfigureAwait(false);
            RunOnUiThread(() =>
            {
                if (!token.IsCancellationRequested)
                    view.LoadUrl(EmbeddedWebView.Origin.AbsoluteUri);
            });
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception error)
        {
            RunOnUiThread(() => { if (!token.IsCancellationRequested) ShowStartupError(error); });
        }
    }

    /// <inheritdoc />
    protected override void OnResume()
    {
        base.OnResume();
        resumed = true;
        webView?.OnResume();
    }

    /// <inheritdoc />
    protected override void OnPause()
    {
        resumed = false;
        biometrics?.OnActivityPaused();
        geolocation?.StopWatches();
        webView?.OnPause();
        base.OnPause();
    }

    /// <inheritdoc />
    public override void OnRequestPermissionsResult(int requestCode, string[] permissions, Permission[] grantResults)
    {
        base.OnRequestPermissionsResult(requestCode, permissions, grantResults);
        if (requestCode == AndroidGeolocation.PermissionRequestCode) geolocation?.CompletePermissionRequest();
    }

    /// <inheritdoc />
    protected override void OnDestroy()
    {
        var cancellation = stopping.CancelAsync();
        geolocation?.Destroy();
        ReleaseWebView();
        _ = StopAsync(cancellation);
        base.OnDestroy();
    }

    /// <summary>Emits an event to the connected document on the UI thread.</summary>
    /// <typeparam name="T">Generated event payload type.</typeparam>
    /// <param name="payload">Event data.</param>
    /// <returns>A task that completes after dispatch.</returns>
    protected Task EmitAsync<T>(T payload) where T : IEvent => OnUiThread(() =>
    {
        session?.Document?.Emit(payload);
        return Task.FromResult(true);
    });

    /// <summary>Requests a typed response from the connected document.</summary>
    /// <typeparam name="TResult">The frontend response type.</typeparam>
    /// <param name="request">Generated request payload.</param>
    /// <param name="cancellationToken">Cancels the pending request.</param>
    /// <param name="timeout">Maximum wait, which defaults to 30 seconds.</param>
    /// <returns>The frontend handler's response.</returns>
    protected Task<TResult> RequestAsync<TResult>(IRequest<TResult> request,
        CancellationToken cancellationToken = default, TimeSpan? timeout = null) =>
        OnUiThread(() => (session?.Document ?? throw new InvalidOperationException("No connected document."))
            .RequestAsync(request, timeout ?? TimeSpan.FromSeconds(30), cancellationToken));

    internal bool CanUseGeolocation => resumed && !stopping.IsCancellationRequested && webView is not null;

    internal bool CanPromptBiometrics => resumed && HasWindowFocus && !stopping.IsCancellationRequested && webView is not null;

    internal bool CanOpenUrl => resumed && HasWindowFocus && !stopping.IsCancellationRequested && webView is not null;

    internal Task<T> OnUiThread<T>(Func<Task<T>> work)
    {
        var result = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        RunOnUiThread(async () =>
        {
            try { result.TrySetResult(await work().ConfigureAwait(false)); }
            catch (OperationCanceledException error) { result.TrySetCanceled(error.CancellationToken); }
            catch (Exception error) { result.TrySetException(error); }
        });
        return result.Task;
    }

    internal Task<bool> RunHapticsAsync(Func<WebView, bool> play, CancellationToken cancellationToken) => OnUiThread(() =>
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult(resumed && !stopping.IsCancellationRequested && webView is { } view && play(view));
    });

    internal Task<T> RunClipboardAsync<T>(Func<T> work) => OnUiThread(() =>
    {
        if (!resumed || !HasWindowFocus || stopping.IsCancellationRequested || webView is null)
            throw new MobileClipboardUnavailableException();
        return Task.FromResult(work());
    });

    private void ReleaseWebView()
    {
        biometrics?.StopPrompt();
        geolocation?.StopWatches();
        client?.Disconnect();
        if (webView is not { } view) return;
        webView = null;
        if (view.Parent is global::Android.Views.ViewGroup parent) parent.RemoveView(view);
        view.Destroy();
        view.Dispose();
        client?.Dispose();
        client = null;
    }

    private void ShowStartupError(Exception error)
    {
        global::Android.Util.Log.Error("Sharpite", error.ToString());
        ShowWebViewError("Sharpite could not start this app.");
    }

    private void ShowWebViewError(string message)
    {
        ReleaseWebView();
        SetContentView(new TextView(this) { Text = message });
    }

    private async Task StopAsync(Task cancellation)
    {
        try
        {
            await Task.WhenAll(startup, cancellation).ConfigureAwait(false);
            if (session is { } bridge) await bridge.DisposeAsync().ConfigureAwait(false);
        }
        catch (Exception error) { global::Android.Util.Log.Error("Sharpite", error.ToString()); }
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
            catch (Exception error) { global::Android.Util.Log.Error("Sharpite", error.ToString()); }
            finally { stopping.Dispose(); }
        }
    }
}
