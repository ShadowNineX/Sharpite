using Microsoft.Extensions.DependencyInjection;
using Sharpite;

var builder = SharpiteApp.CreateBuilder(args)
    .UseBackend(args.Contains("--chromium") ? WebViewBackend.Chromium : WebViewBackend.System)
    .Identity("org.sharpite.demo", "Sharpite Demo")
    .DeepLink("sharpite-demo")
    .RecoverWebViews()
    .MainWindow(window => window.Title("Sharpite Demo").Size(1120, 770).MinSize(400, 320)
        .Borderless(args.Contains("--borderless"))
        .AcceptFileDrops()
        .AllowDesktop(DesktopAccess.Theme | DesktopAccess.FileDrops | DesktopAccess.Window | DesktopAccess.WebView | DesktopAccess.Dialogs
            | DesktopAccess.AppInfo | DesktopAccess.Displays))
    .Expose<IDemoService>();
if (args.Contains("--smoke"))
    builder.MainWindow(window => window.Profile("smoke")
        .AllowDesktop(DesktopAccess.WebViewData | DesktopAccess.Activation | DesktopAccess.AppLifecycle | DesktopAccess.WindowManagement | DesktopAccess.Paths)
        .Menu(menu => menu.Submenu("Test", commands => commands.Item("Refresh", "Ctrl+Shift+R", () => { })
            .Separator().Checkbox("Checked", true, _ => { }).Disabled("Disabled"))));
if (args.Contains("--smoke") && args.Contains("--test-shell") && OperatingSystem.IsWindows())
{
    builder.MainWindow(window => window.AllowDesktop(DesktopAccess.Taskbar | DesktopAccess.AppActions));
    if (Environment.GetEnvironmentVariable("GITHUB_ACTIONS") == "true")
        builder.UseAppActions(tasks => tasks.Item("new", "New document").Item("open", "Open document"));
}
if (args.Contains("--transparent"))
    builder.MainWindow(window => window.TransparentBackground().Navigate("/?transparent"));
builder.Services.AddSingleton<DemoService>();
builder.Services.AddSingleton<IDemoService>(sp => sp.GetRequiredService<DemoService>());

if (!args.Contains("--no-tray"))
    builder.UseTray(tray => tray.Tooltip("Sharpite Demo")
        .Menu(menu => menu.Open("Show demo")
            .Item("Send test event", app => _ = app.BroadcastAsync(new Pulse("Tray")))
            .Separator().Quit("Exit demo")));

using var app = builder.Build();
if (args.Contains("--smoke"))
{
    if (args.Contains("--test-dev-host"))
    {
        if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable("SHARPITE_DEV_ROOT")))
            throw new InvalidOperationException("The development runner did not start a live session.");
        if (OperatingSystem.IsWindows() &&
            !string.Equals(Path.GetFileName(Environment.ProcessPath), "Sharpite.Demo.exe", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("The Windows development session lost its app identity.");
        Console.WriteLine("PASS: live development session uses the expected desktop host");
    }
    Environment.ExitCode = 1;
    _ = Task.Delay(TimeSpan.FromSeconds(20)).ContinueWith(_ => app.Quit());
}
app.Run();

/// <summary>Reports the field that needs a value before the app can greet the user.</summary>
public sealed class GreetingError() : JsException<string>("name_required", "Enter a name.", "name");

/// <summary>Desktop actions available to the demo page.</summary>
public interface IDemoService
{
    /// <summary>Ask the current page for the text selected by the user.</summary>
    Task<string> ReadSelectionAsync();
    /// <summary>Broadcast a pulse to every subscribed demo window.</summary>
    Task SendPulseAsync();
    /// <summary>Show a file dialog and return the selected path, or null on cancel.</summary>
    Task<string?> PickFileAsync();
    /// <summary>Send a notification through the desktop host.</summary>
    /// <returns>Feedback about submission and potential banner suppression.</returns>
    Task<string> NotifyAsync();
    /// <summary>Quit even if the main window is hidden in the tray.</summary>
    void Exit();
}

/// <summary>Demonstrates calling the window API from a dependency-injected service.</summary>
/// <param name="app">The current desktop application.</param>
public sealed class DemoService(SharpiteApp app) : IDemoService
{
    /// <inheritdoc />
    public Task<string> ReadSelectionAsync() => app.MainWindow.RequestAsync(new GetSelection());
    /// <inheritdoc />
    public Task SendPulseAsync() => app.BroadcastAsync(new Pulse("C#"));
    /// <inheritdoc />
    public Task<string?> PickFileAsync() => app.MainWindow.PickFileAsync();
    /// <inheritdoc />
    public async Task<string> NotifyAsync() =>
        await app.NotifyAsync("Sharpite", "Your C# service sent a notification.") switch
        {
            NotificationResult.Unavailable => "Desktop notifications are unavailable.",
            NotificationResult.BannerMayBeHidden => "Sent. Windows may hide the banner. Check Win + N.",
            _ when OperatingSystem.IsWindows() => "Sent to Windows. Press Win + N to check notifications.",
            _ => "Notification requested."
        };
    /// <inheritdoc />
    public void Exit() => app.Quit();

    /// <summary>Format a greeting for the name entered on the page.</summary>
    /// <param name="name">Name from the form.</param>
    /// <param name="ending">Optional punctuation. Pass null to leave it off.</param>
    /// <returns>A greeting with surrounding whitespace removed from the name.</returns>
    [JsFunction, JsThrows<GreetingError>]
    public static string Greet(string name, string? ending = "!") => string.IsNullOrWhiteSpace(name)
        ? throw new GreetingError() : $"Hello, {name.Trim()}{ending}";

    /// <summary>Check whether the app was launched for the automated round trip.</summary>
    [JsFunction]
    public static bool IsSmokeTest() => Environment.GetCommandLineArgs().Contains("--smoke");

    /// <summary>Check the bridge round trip and optionally test independent routing in a second window.</summary>
    /// <param name="value">Results reported by the frontend.</param>
    [JsFunction]
    public async Task CompleteSmokeTest(string value)
    {
        if (!IsSmokeTest()) return;
        if (value == "Hello, Sharpite!|C#|Sharpite")
        {
            if (OperatingSystem.IsWindows() && Environment.GetCommandLineArgs().Contains("--test-notification"))
            {
                if (await app.NotifyAsync("Sharpite", "CI submission check") == NotificationResult.Unavailable) return;
                Console.WriteLine("PASS: Windows accepted a notification without a configured tray");
            }
            if (Environment.GetCommandLineArgs().Contains("--test-clipboard"))
            {
                // Only used on disposable CI desktops. Never inspect preexisting clipboard data.
                const string example = "Sharpite · ÅÄÖ · 日本語";
                await app.WriteClipboardTextAsync(example);
                if (await app.ReadClipboardTextAsync() != example) return;
                await app.ClearClipboardAsync();
                if (!string.IsNullOrEmpty(await app.ReadClipboardTextAsync())) return;
                Console.WriteLine("PASS: native Unicode clipboard round trip and clear");
            }
            if (Environment.GetCommandLineArgs().Contains("--two-windows"))
            {
                app.Dispatch(() =>
                {
                    app.OpenWindow("transient", window => window.Navigate("/?transient")).Close();
                    app.OpenWindow("preview", window =>
                        window.Title("Sharpite preview").Size(750, 540).Navigate("/?preview")
                            .AllowDesktop(DesktopAccess.WindowManagement));
                });
                return;
            }
        }
        else if (value == "preview" && Environment.GetCommandLineArgs().Contains("--two-windows"))
        {
            var preview = app.GetWindow("preview");
            await WaitForTransientCloseAsync();
            await app.BroadcastAsync(new Pulse("All"));
            await preview.EmitAsync(new Pulse("Preview"));
            var states = await Task.WhenAll(
                app.MainWindow.RequestAsync(new GetPulseState()),
                preview.RequestAsync(new GetPulseState()));
            if (states[0] != "2:All" || states[1] != "2:Preview") return;
            Console.WriteLine("PASS: independent subscriptions, targeted events and requests in two windows");
        }
        else return;
        Console.WriteLine("PASS: native webview, generated C# call, broadcast and typed frontend request");
        Environment.ExitCode = 0;
        app.Quit();
    }

    private async Task WaitForTransientCloseAsync()
    {
        for (var attempt = 0; attempt < 100; attempt++)
        {
            if (!app.TryGetWindow("transient", out _)) return;
            await Task.Delay(25);
        }
        throw new TimeoutException("The startup window did not close.");
    }
}

/// <summary>A notification from the tray or a C# service.</summary>
/// <param name="Source">The origin of the action.</param>
public sealed record Pulse(string Source) : IEvent;
/// <summary>Ask the targeted window to return its current selection.</summary>
public sealed record GetSelection : IRequest<string>;

/// <summary>Read the event count and last source in a particular window.</summary>
public sealed record GetPulseState : IRequest<string>;
