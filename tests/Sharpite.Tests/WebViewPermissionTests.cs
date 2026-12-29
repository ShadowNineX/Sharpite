using Xunit;
using static Sharpite.WebViewPermission;
using static Sharpite.WebViewPermissionDecision;

namespace Sharpite.Tests;

/// <summary>Checks host browser permissions without opening a permission prompt or accessing devices.</summary>
public sealed class WebViewPermissionTests
{
    /// <summary>User agents cannot inject headers, and Windows separates browser profiles by user agent.</summary>
    [Fact]
    public async Task UserAgentValidatesTheHeaderAndKeepsNormalProfiles()
    {
        await using var app = SharpiteApp.CreateBuilder().Build();
        var options = new WindowOptions("main").Profile("shared");
        foreach (var invalid in new[] { "", " leading", "trailing ", "A\r\nOther: header", "A\tB", "A\0B", "café", new string('A', 1025) })
            Assert.Throws<ArgumentException>(() => options.UseWebViewUserAgent(invalid));
        var standard = new Window(app, 1, options, null, null).ProfileKey;
        Assert.Same(options, options.UseWebViewUserAgent("SharpiteFixture/1.0 (desktop)"));
        var selected = new Window(app, 2, options, null, null);
        var custom = selected.ProfileKey;
        Assert.Equal(custom, new Window(app, 3, options, null, null).ProfileKey);
        if (Native.Windows)
        {
            Assert.NotEqual(standard, custom);
            options.UseWebViewUserAgent("SharpiteFixture/2.0");
            Assert.NotEqual(custom, new Window(app, 4, options, null, null).ProfileKey);
        }
        options.UseWebViewUserAgent(null);
        Assert.Equal(standard, new Window(app, 5, options, null, null).ProfileKey);
        Assert.Equal(custom, selected.ProfileKey);
    }

    /// <summary>Browser and Sharpite binding permissions are independent and overrides are opt-in.</summary>
    [Fact]
    public void BrowserPermissionsAreValidatedAndResettable()
    {
        var options = new WindowOptions("main");
        options.AllowDesktop(DesktopAccess.ClipboardRead | DesktopAccess.Notifications);
        Assert.Equal(default, options.WebPermissions);
        Assert.Throws<ArgumentOutOfRangeException>(() => options.SetWebViewPermission((WebViewPermission)8, Allow));
        Assert.Throws<ArgumentOutOfRangeException>(() => options.SetWebViewPermission(Microphone, (WebViewPermissionDecision)3));
        Assert.Same(options, options.SetWebViewPermission(ClipboardRead, Deny));
        Assert.Equal(Deny, options.WebPermissions.Decide("clipboard-read"));
        Assert.Equal(Default, options.WebPermissions.Decide("notifications"));
        Assert.Equal(Deny, options.WebPermissions.Decide("unknown"));
        options.SetWebViewPermission(ClipboardRead, Default);
        Assert.Equal(default, options.WebPermissions);
    }

    /// <summary>A combined media request requires both grants and respects either explicit denial.</summary>
    [Theory]
    [InlineData(Allow, Allow, Allow)]
    [InlineData(Allow, Default, Default)]
    [InlineData(Default, Allow, Default)]
    [InlineData(Default, Default, Default)]
    [InlineData(Allow, Deny, Deny)]
    [InlineData(Deny, Allow, Deny)]
    [InlineData(Default, Deny, Deny)]
    [InlineData(Deny, Default, Deny)]
    [InlineData(Deny, Deny, Deny)]
    public void CombinedCaptureChecksBothDevices(WebViewPermissionDecision camera, WebViewPermissionDecision audio,
        WebViewPermissionDecision expected)
    {
        var options = new WindowOptions("media").SetWebViewPermission(Camera, camera).SetWebViewPermission(Microphone, audio);
        Assert.Equal(expected, options.WebPermissions.Decide("camera+microphone"));
    }

    /// <summary>Remote grants require a matching caller and committed origin, including the port.</summary>
    [Fact]
    public async Task RemoteNavigationCannotCarryOverDeviceGrants()
    {
        await using var app = SharpiteApp.CreateBuilder().Build();
        const string origin = "https://example.org:8443";
        var options = new WindowOptions("main").Navigate(origin + "/call").SetWebViewPermission(Camera, Allow)
            .SetWebViewPermission(Microphone, Deny).AllowOrigin("https://peer.example.org", "read");
        var window = new Window(app, 1, options, null, null);
        options.SetWebViewPermission(Microphone, Allow);
        Assert.Equal(1, window.BrowserPermission("enabled", ""));
        Assert.Equal((int)Deny, window.BrowserPermission("camera", origin));
        window.Committed(origin + "/call");
        Assert.Equal((int)Allow, window.BrowserPermission("camera", origin + "/other"));
        Assert.Equal((int)Deny, window.BrowserPermission("microphone", origin));
        foreach (var other in new[] { "", "null", "about:blank", "https://example.org", "http://example.org:8443",
                     "https://user@example.org:8443", "https://peer.example.org", "https://example.org.attacker.test:8443" })
            Assert.Equal((int)Deny, window.BrowserPermission("camera", other));
        window.Committed("https://peer.example.org/other");
        Assert.Equal((int)Deny, window.BrowserPermission("camera", origin));
        Assert.Equal((int)Deny, window.BrowserPermission("camera", "https://peer.example.org"));
        window.Committed(origin);
        window.EndDocument();
        Assert.Equal((int)Deny, window.BrowserPermission("camera", origin));
        Assert.Equal((int)Deny, app.HandleEvent(99, 28, "camera", origin));
    }

    /// <summary>Profile selection isolates explicit overrides from existing browser settings.</summary>
    [Fact]
    public async Task PoliciesShareOnlyEquivalentProfiles()
    {
        await using var app = SharpiteApp.CreateBuilder().Build();
        Window Create(WebViewPermissionDecision decision, string? url = null)
        {
            var options = new WindowOptions("main").Profile("named").SetWebViewPermission(Notifications, decision);
            if (url is not null) options.Navigate(url);
            return new Window(app, 1, options, null, null);
        }
        var original = Create(Default);
        Assert.Equal(0, original.BrowserPermission("enabled", ""));
        var allowed = Create(Allow);
        allowed.Committed(allowed.BaseUri.AbsoluteUri);
        Assert.Equal((int)Allow, allowed.BrowserPermission("notifications", allowed.BaseUri.AbsoluteUri));
        if (OperatingSystem.IsMacOS()) return;
        Assert.NotEqual(original.ProfileKey, allowed.ProfileKey);
        Assert.NotEqual(allowed.ProfileKey, Create(Deny).ProfileKey);
        Assert.NotEqual(allowed.ProfileKey, Create(Allow, "https://example.org").ProfileKey);
        Assert.Equal(Create(Allow, "https://example.org/one").ProfileKey, Create(Allow, "https://example.org/two").ProfileKey);
    }

    /// <summary>WebView2 general autofill and permission profiles remain separate from normal browsing profiles.</summary>
    [Fact]
    public async Task AutofillSettingUsesASeparateProfile()
    {
        await using var app = SharpiteApp.CreateBuilder().Build();
        var options = new WindowOptions("main").Profile("shared");
        var original = new Window(app, 1, options, null, null);
        Assert.Same(options, options.DisableWebView2GeneralAutofill());
        var isolated = new Window(app, 2, options, null, null);

        Assert.NotEqual(original.ProfileKey, isolated.ProfileKey);
        Assert.Equal(isolated.ProfileKey, new Window(app, 3, options, null, null).ProfileKey);
        options.DisableWebView2GeneralAutofill(false);
        Assert.Equal(original.ProfileKey, new Window(app, 4, options, null, null).ProfileKey);
        Assert.NotEqual(isolated.ProfileKey, original.ProfileKey);
        if (!OperatingSystem.IsWindows())
            Assert.Throws<PlatformNotSupportedException>(() => isolated.CreateShell());
    }

    /// <summary>Scrollbar settings compose with autofill without sharing an incompatible WebView2 data directory.</summary>
    [Fact]
    public async Task ScrollbarStyleUsesASeparateProfile()
    {
        await using var app = SharpiteApp.CreateBuilder().Build();
        var options = new WindowOptions("main").Profile("shared");
        var standard = new Window(app, 1, options, null, null).ProfileKey;
        Assert.Same(options, options.UseWebView2OverlayScrollbars());
        var overlay = new Window(app, 2, options, null, null).ProfileKey;
        options.DisableWebView2GeneralAutofill();
        var combined = new Window(app, 3, options, null, null).ProfileKey;
        options.UseWebView2OverlayScrollbars(false);
        var autofillDisabled = new Window(app, 4, options, null, null).ProfileKey;
        Assert.Equal(4, new[] { standard, overlay, combined, autofillDisabled }.Distinct().Count());
        options.UseWebView2OverlayScrollbars();
        Assert.Equal(combined, new Window(app, 5, options, null, null).ProfileKey);
    }

    /// <summary>InPrivate settings are isolated from persistent browsing and captured at window creation.</summary>
    [Fact]
    public async Task InPrivateModeUsesASeparateProfile()
    {
        await using var app = SharpiteApp.CreateBuilder().Build();
        var options = new WindowOptions("main").Profile("shared").UseWebView2OverlayScrollbars();
        var persistent = new Window(app, 1, options, null, null);
        Assert.Same(options, options.UseWebView2InPrivateMode());
        var privateWindow = new Window(app, 2, options, null, null);

        Assert.NotEqual(persistent.ProfileKey, privateWindow.ProfileKey);
        Assert.Equal(privateWindow.ProfileKey, new Window(app, 3, options, null, null).ProfileKey);
        options.UseWebView2InPrivateMode(false);
        Assert.Equal(persistent.ProfileKey, new Window(app, 4, options, null, null).ProfileKey);
        Assert.NotEqual(persistent.ProfileKey, privateWindow.ProfileKey);
        if (!OperatingSystem.IsWindows())
            Assert.Throws<PlatformNotSupportedException>(() => privateWindow.CreateShell());
    }

    /// <summary>Download policy is per window and keeps the configured browsing profile.</summary>
    [Fact]
    public async Task DownloadBlockingDoesNotChangeTheProfile()
    {
        await using var app = SharpiteApp.CreateBuilder().Build();
        var options = new WindowOptions("main").Profile("shared").UseWebView2InPrivateMode();
        var originalProfile = new Window(app, 1, options, null, null).ProfileKey;
        Assert.Same(options, options.DisableWebView2Downloads());
        Assert.Equal(WebView2StartOptions.InPrivate | WebView2StartOptions.DisableDownloads, options.WebView2Options);
        Assert.Equal(originalProfile, new Window(app, 2, options, null, null).ProfileKey);
        Assert.Same(options, options.DisableWebView2Downloads(false));
        Assert.Equal(WebView2StartOptions.InPrivate, options.WebView2Options);
    }

    /// <summary>Browser zoom is opt-in to disable and composes without changing the configured profile.</summary>
    [Fact]
    public async Task ZoomControlsArePerWindowAndKeepTheConfiguredProfile()
    {
        await using var app = SharpiteApp.CreateBuilder().Build();
        var standard = new WindowOptions("standard").Profile("shared").DisableWebView2Downloads();
        var configured = new WindowOptions("configured").Profile("shared").DisableWebView2Downloads();
        Assert.Equal(WebView2StartOptions.DisableDownloads, configured.WebView2Options);
        Assert.Same(configured, configured.DisableWebView2ZoomControls());
        Assert.Equal(WebView2StartOptions.DisableDownloads | WebView2StartOptions.DisableZoomControls, configured.WebView2Options);
        Assert.Equal(WebView2StartOptions.DisableDownloads, standard.WebView2Options);
        Assert.Equal(new Window(app, 1, standard, null, null).ProfileKey, new Window(app, 2, configured, null, null).ProfileKey);
        Assert.Same(configured, configured.DisableWebView2ZoomControls(false));
        Assert.Equal(WebView2StartOptions.DisableDownloads, configured.WebView2Options);
    }

    /// <summary>The Windows zoom setting is rejected before creating a shell with a different browser backend.</summary>
    [Fact]
    public async Task ZoomControlsRequireTheWindowsSystemWebview()
    {
        await using var app = SharpiteApp.CreateBuilder().UseBackend(WebViewBackend.Chromium).Build();
        var options = new WindowOptions("zoom").DisableWebView2ZoomControls();
        var window = new Window(app, 1, options, null, null);
        options.DisableWebView2ZoomControls(false);
        Assert.Throws<PlatformNotSupportedException>(() => window.CreateShell());
    }

    /// <summary>Browser accelerator control composes per window without changing profile selection.</summary>
    [Fact]
    public async Task BrowserAcceleratorKeysArePerWindowAndKeepTheConfiguredProfile()
    {
        await using var app = SharpiteApp.CreateBuilder().Build();
        var standard = new WindowOptions("standard").Profile("shared").DisableWebView2ZoomControls();
        var configured = new WindowOptions("configured").Profile("shared").DisableWebView2ZoomControls();
        Assert.Same(configured, configured.DisableWebView2BrowserAcceleratorKeys());
        Assert.Equal(WebView2StartOptions.DisableZoomControls | WebView2StartOptions.DisableBrowserAcceleratorKeys, configured.WebView2Options);
        Assert.Equal(WebView2StartOptions.DisableZoomControls, standard.WebView2Options);
        Assert.Equal(new Window(app, 1, standard, null, null).ProfileKey, new Window(app, 2, configured, null, null).ProfileKey);
        Assert.Same(configured, configured.DisableWebView2BrowserAcceleratorKeys(false));
        Assert.Equal(WebView2StartOptions.DisableZoomControls, configured.WebView2Options);
    }

    /// <summary>The accelerator setting requires the Windows system webview and is snapshotted for the window.</summary>
    [Fact]
    public async Task BrowserAcceleratorKeysRequireTheWindowsSystemWebview()
    {
        await using var app = SharpiteApp.CreateBuilder().UseBackend(WebViewBackend.Chromium).Build();
        var options = new WindowOptions("accelerators").DisableWebView2BrowserAcceleratorKeys();
        var window = new Window(app, 1, options, null, null);
        options.DisableWebView2BrowserAcceleratorKeys(false);
        Assert.Throws<PlatformNotSupportedException>(() => window.CreateShell());
    }

    /// <summary>Swipe navigation is per window, while explicit password policies get distinct profiles.</summary>
    [Fact]
    public async Task WebView2InteractionSettingsKeepPasswordPoliciesIsolated()
    {
        await using var app = SharpiteApp.CreateBuilder().Build();
        var options = new WindowOptions("test").Profile("shared");
        string Profile() => new Window(app, 1, options, null, null).ProfileKey;
        var standard = Profile();
        options.AllowWebView2SwipeNavigation(false);
        Assert.Equal(WebView2StartOptions.DisableSwipeNavigation, options.WebView2Options);
        Assert.Equal(standard, Profile());
        options.AllowWebView2SwipeNavigation().EnableWebView2PasswordAutosave(false);
        Assert.Equal(WebView2StartOptions.EnableSwipeNavigation | WebView2StartOptions.DisablePasswordAutosave, options.WebView2Options);
        var noPasswords = Profile();
        Assert.NotEqual(standard, noPasswords);
        options.EnableWebView2PasswordAutosave();
        var savePasswords = Profile();
        Assert.NotEqual(standard, savePasswords);
        Assert.NotEqual(noPasswords, savePasswords);
        options.EnableWebView2PasswordAutosave(null).AllowWebView2SwipeNavigation(null);
        Assert.Equal(WebView2StartOptions.None, options.WebView2Options);
        Assert.Equal(standard, Profile());
    }

    /// <summary>Explicit startup settings require Windows WebView2, even after the caller resets its options.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ExplicitInteractionSettingsRequireWindowsWebView2(bool swipe)
    {
        await using var app = SharpiteApp.CreateBuilder().UseBackend(WebViewBackend.Chromium).Build();
        var options = new WindowOptions("test");
        if (swipe) options.AllowWebView2SwipeNavigation();
        else options.EnableWebView2PasswordAutosave(false);
        var window = new Window(app, 1, options, null, null);
        options.AllowWebView2SwipeNavigation(null).EnableWebView2PasswordAutosave(null);
        Assert.Throws<PlatformNotSupportedException>(() => window.CreateShell());
    }
}
