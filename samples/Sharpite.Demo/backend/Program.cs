using Microsoft.Extensions.DependencyInjection;
using Sharpite;

var builder = SharpiteApp.CreateBuilder(args)
    .MainWindow(window => window.Title("Sharpite Demo").Size(1120, 770).MinSize(400, 320)
        .Borderless(args.Contains("--borderless"))
        .AllowDesktop(DesktopAccess.Window | DesktopAccess.WebView | DesktopAccess.Dialogs
            | DesktopAccess.AppInfo | DesktopAccess.Displays))
    .Expose<IDemoService>();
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
    Environment.ExitCode = 1;
    _ = Task.Delay(TimeSpan.FromSeconds(20)).ContinueWith(_ => app.Quit());
}
app.Run();

/// <summary>Desktop actions available to the demo page.</summary>
public interface IDemoService
{
    /// <summary>Ask the current page for the text selected by the user.</summary>
    Task<string> ReadSelectionAsync();
    /// <summary>Broadcast a pulse to every subscribed demo window.</summary>
    Task SendPulseAsync();
    /// <summary>Show a file dialog and return the selected path, or null on cancel.</summary>
    Task<string?> PickFileAsync();
    /// <summary>Show a notification through the desktop host.</summary>
    void Notify();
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
    public void Notify() => app.Notify("Sharpite", "Your C# service sent a notification.");
    /// <inheritdoc />
    public void Exit() => app.Quit();

    /// <summary>Format a greeting for the name entered on the page.</summary>
    /// <param name="name">Name from the form.</param>
    /// <returns>A greeting with surrounding whitespace removed from the name.</returns>
    [JsFunction]
    public static string Greet(string name) => $"Hello, {name.Trim()}!";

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
                        window.Title("Sharpite preview").Size(750, 540).Navigate("/?preview"));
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
