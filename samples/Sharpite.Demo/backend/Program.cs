using Microsoft.Extensions.DependencyInjection;
using System.Runtime.CompilerServices;
using Sharpite;
using Sharpite.Samples;

var smokeDocumentExtension = ReadSmokeDocumentExtension(args);
var installerProbe = InstallerActivationProbe.Read();
var builder = SharpiteApp.CreateBuilder(args)
    .UseBackend(args.Contains("--chromium") ? WebViewBackend.Chromium : WebViewBackend.System)
    .Identity("org.sharpite.demo", "Sharpite Demo")
    .DeepLink("sharpite-demo")
    .HandleFileExtension(smokeDocumentExtension ?? "spdoc")
    .RecoverWebViews()
    .MainWindow(window => window.Title("Sharpite Demo").Size(1120, 770).MinSize(400, 320)
        .Borderless(args.Contains("--borderless"))
        .AcceptFileDrops()
        .AllowDesktop(DesktopAccess.Theme | DesktopAccess.FileDrops | DesktopAccess.Window | DesktopAccess.WebView | DesktopAccess.Dialogs
            | DesktopAccess.AppInfo | DesktopAccess.Displays))
    .Expose<IDemoService>();
if (installerProbe is not null)
    builder.DeepLink(installerProbe.Scheme).HandleFileExtension(installerProbe.Extension);
if (args.Contains("--smoke"))
    builder.MainWindow(window => window.Profile("smoke").UseMacBinaryAssets()
        .AllowDesktop(DesktopAccess.WebViewData | DesktopAccess.Activation | DesktopAccess.AppLifecycle
            | DesktopAccess.WindowManagement | DesktopAccess.Paths | DesktopAccess.OsInfo)
        .Menu(menu => menu.Submenu("Test", commands => commands.Item("Refresh", "Ctrl+Shift+R", () => { })
            .Separator().Checkbox("Checked", true, _ => { }).Disabled("Disabled"))));
if (args.Contains("--test-size-constraints"))
    builder.MainWindow(window => window.SizeConstraints(new(MaxWidth: 800)));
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

if (!args.Contains("--no-tray") && installerProbe is null)
    builder.UseTray(tray => tray.Tooltip("Sharpite Demo")
        .Menu(menu => menu.Open("Show demo")
            .Item("Send test event", app => _ = app.BroadcastAsync(new Pulse("Tray")))
            .Separator().Quit("Exit demo")));

if (args.Contains("--smoke") && args.Contains("--test-dev-host"))
{
    if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable("SHARPITE_DEV_ROOT")))
        throw new InvalidOperationException("The development runner did not start a live session.");
    if (OperatingSystem.IsWindows() &&
        !string.Equals(Path.GetFileName(Environment.ProcessPath), "Sharpite.Demo.exe", StringComparison.OrdinalIgnoreCase))
        throw new InvalidOperationException("The Windows development session lost its app identity.");
    Console.WriteLine("OK: live development session uses the expected desktop host");
}
if (installerProbe is null)
    SmokeTest.Run(builder, args, 20, "native webview, generated C# call, broadcast and typed frontend request");
else
{
    using var app = builder.Build();
    app.WindowReady += window =>
    {
        if (window.Name != "main") return;
        var executable = Environment.ProcessPath ?? throw new InvalidOperationException("Missing the installed apphost path.");
        if (!string.Equals(app.ResolveResource(Path.GetFileName(executable)), executable, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("The installed app did not resolve resources from its executable directory.");
        File.WriteAllLines(Path.Combine(installerProbe.Results, "activation.txt"),
            app.GetInitialDeepLinks().Concat(app.GetInitialFiles()));
        app.Quit();
    };
    app.Run();
}

static string? ReadSmokeDocumentExtension(string[] args)
{
    const string prefix = "--smoke-document-extension=";
    var option = args.FirstOrDefault(argument => argument.StartsWith(prefix, StringComparison.Ordinal));
    if (option is null) return null;
    if (!OperatingSystem.IsMacOS() || !args.Contains("--smoke"))
        throw new ArgumentException("--smoke-document-extension requires a macOS smoke run.");

    var extension = option[prefix.Length..];
    if (extension.Length is < 3 or > 16 || !extension.StartsWith("sp", StringComparison.Ordinal) ||
        extension[2..].Any(character => character is < '0' or > '9'))
        throw new ArgumentException("--smoke-document-extension must be sp followed by one to fourteen digits.");
    return extension;
}

internal sealed record InstallerActivationProbe(string Scheme, string Extension, string Results)
{
    internal static InstallerActivationProbe? Read()
    {
        if (!OperatingSystem.IsWindows()) return null;
        bool sandbox = Environment.UserName == "WDAGUtilityAccount";
        bool ci = Environment.GetEnvironmentVariable("GITHUB_ACTIONS") == "true" &&
            Environment.GetEnvironmentVariable("SHARPITE_CI_RUNNER") == "github-hosted" &&
            Environment.GetEnvironmentVariable("RUNNER_ENVIRONMENT") == "github-hosted" &&
            Environment.GetEnvironmentVariable("RUNNER_OS") == "Windows" &&
            Environment.GetEnvironmentVariable("GITHUB_REPOSITORY") == "ShadowNineX/Sharpite" &&
            Environment.GetEnvironmentVariable("GITHUB_EVENT_NAME") is "push" or "workflow_dispatch";
        if (!sandbox && !ci) return null;
        var config = Path.Combine(AppContext.BaseDirectory, "sharpite-installer-activation-probe.txt");
        if (!File.Exists(config)) return null;
        var lines = File.ReadAllLines(config);
        if (lines.Length != 3) throw new InvalidDataException("Invalid installer activation fixture.");
        var match = System.Text.RegularExpressions.Regex.Match(lines[0], @"\Asharpite-(nsis|msi)-([0-9a-f]{8})\z",
            System.Text.RegularExpressions.RegexOptions.NonBacktracking, TimeSpan.FromSeconds(1));
        if (!match.Success || lines[1] != $"sp{match.Groups[1].Value[0]}{match.Groups[2].Value}")
            throw new InvalidDataException("Invalid installer activation fixture.");
        var results = Path.GetFullPath(lines[2]);
        if (sandbox)
        {
            if (!string.Equals(results, @"C:\SharpiteInstallerResults", StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("Invalid installer activation result directory.");
        }
        else
        {
            string workspace = Environment.GetEnvironmentVariable("GITHUB_WORKSPACE") ?? throw new InvalidDataException("Missing workspace.");
            string artifacts = Path.Combine(Path.GetFullPath(workspace), "artifacts");
            string nonce = match.Groups[2].Value;
            if (!new[] { "currentUser", "perMachine" }.Any(scope => string.Equals(results,
                Path.Combine(artifacts, $"windows-installer-{scope}-{nonce}", "results"), StringComparison.OrdinalIgnoreCase)))
                throw new InvalidDataException("Invalid installer activation result directory.");
        }
        return new(lines[0], lines[1], results);
    }
}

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
    /// <summary>Streams progress values to exercise incremental delivery in the demo smoke test.</summary>
    [JsThrows<GreetingError>]
    IAsyncEnumerable<string?> ReadChunksAsync(string? prefix = "chunk", CancellationToken cancellationToken = default);
    /// <summary>Returns a fixed-size payload used to check the binary bridge.</summary>
    BinaryResult ReadBytes(int length);
    /// <summary>Returns an empty and a populated chunk through the binary stream.</summary>
    IAsyncEnumerable<BinaryResult> ReadByteChunksAsync();
    /// <summary>Checks that an uploaded payload matches the smoke test pattern.</summary>
    bool CheckBytes(int length, BinaryInput data);
    /// <summary>Streams an uploaded payload after a zero-length item.</summary>
    IAsyncEnumerable<BinaryResult> EchoByteChunksAsync(BinaryInput data);
    /// <summary>Quit even if the main window is hidden in the tray.</summary>
    void Exit();
}

/// <summary>Demonstrates calling the window API from a dependency-injected service.</summary>
/// <param name="app">The current desktop application.</param>
public sealed class DemoService(SharpiteApp app) : IDemoService
{
    private readonly TaskCompletionSource transientClosed = new(TaskCreationOptions.RunContinuationsAsynchronously);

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
    public async IAsyncEnumerable<string?> ReadChunksAsync(string? prefix = "chunk",
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        yield return prefix;
        await Task.Yield();
        cancellationToken.ThrowIfCancellationRequested();
        if (prefix == "fail") throw new GreetingError();
        yield return "complete";
    }

    /// <inheritdoc />
    public BinaryResult ReadBytes(int length)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(length);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(length, 1024 * 1024);
        var bytes = new byte[length];
        for (var i = 0; i < bytes.Length; i++) bytes[i] = (byte)(i % 251);
        return new(bytes);
    }

    /// <inheritdoc />
    public async IAsyncEnumerable<BinaryResult> ReadByteChunksAsync()
    {
        yield return default;
        await Task.Yield();
        yield return ReadBytes(257);
    }

    /// <inheritdoc />
    public bool CheckBytes(int length, BinaryInput data)
    {
        if (data.Bytes.Length != length) return false;
        var bytes = data.Bytes.Span;
        for (var i = 0; i < bytes.Length; i++)
            if (bytes[i] != i % 251) return false;
        return true;
    }

    /// <inheritdoc />
    public async IAsyncEnumerable<BinaryResult> EchoByteChunksAsync(BinaryInput data)
    {
        yield return default;
        await Task.Yield();
        yield return new(data.Bytes);
    }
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
    public bool IsSmokeTest()
    {
        if (app.Services.GetService<SmokeTest>() is not { } smoke) return false;
        smoke.Begin("the main page to navigate back and finish the desktop checks");
        return true;
    }

    /// <summary>Check the bridge round trip and optionally test independent routing in a second window.</summary>
    /// <param name="value">Results reported by the frontend.</param>
    [JsFunction]
    public async Task CompleteSmokeTest(string value)
    {
        if (app.Services.GetService<SmokeTest>() is not { } smoke) return;
        var args = app.GetInitialArguments();
        try
        {
            const string mainResult = "Hello, Sharpite!|C#|Sharpite";
            const string largeStreamResult = mainResult + "|binary-stream-614400";
            if (value is mainResult or largeStreamResult)
            {
                await CheckDesktopAsync(smoke, args);
                if (value == largeStreamResult)
                    Console.WriteLine("PASS: packaged binary stream returned a validated 600 KiB item");
                if (args.Contains("--two-windows"))
                {
                    smoke.WaitingFor("the preview and viewer checks");
                    app.Dispatch(OpenPreview);
                    return;
                }
            }
            else if (value == "preview" && args.Contains("--two-windows"))
                await CheckRoutingAsync(smoke);
            else throw new InvalidOperationException("Unexpected greeting, pulse or selected text.");
            smoke.Pass();
        }
        catch (Exception error)
        {
            smoke.Fail(error.Message);
        }
    }

    private async Task CheckDesktopAsync(SmokeTest smoke, string[] args)
    {
        if (args.Contains("--test-packaged-activation"))
        {
            if (OperatingSystem.IsMacOS())
            {
                if ((await File.ReadAllTextAsync(app.ResolveResource("help.txt"), app.Stopping)).TrimEnd() != "A bundled resource")
                    throw new InvalidOperationException("The fixture resource did not resolve from the macOS bundle.");
            }
            else if (Environment.ProcessPath is not { } executable ||
                app.ResolveResource(Path.GetFileName(executable)) != executable)
                throw new InvalidOperationException("The installed app did not resolve resources from its executable directory.");
            Console.WriteLine("OK: packaged app resource directory and resolution");
        }
        const string sidecarArgument = "--smoke-sidecar-bundle=";
        if (args.SingleOrDefault(arg => arg.StartsWith(sidecarArgument, StringComparison.Ordinal)) is { } sidecarBundle)
        {
            var install = sidecarBundle[sidecarArgument.Length..];
            var executableDirectory = Path.Combine(install, "Contents", "MacOS");
            var expected = Path.Combine(executableDirectory, "sidecars", "fixture-helper");
            var resolved = app.ResolveSidecar("fixture-helper");
            if (!OperatingSystem.IsMacOS() || Path.GetDirectoryName(Environment.ProcessPath) != executableDirectory ||
                resolved != expected || app.ResolveSidecar("fixture-helper.exe") != expected ||
                await File.ReadAllTextAsync(resolved, app.Stopping) != "A bundled sidecar fixture\n")
                throw new InvalidOperationException("The fixture sidecar did not resolve from the installed macOS bundle.");
            Console.WriteLine("OK: installed macOS bundle sidecar path and bytes");
        }
        if (OperatingSystem.IsWindows() && args.Contains("--test-notification"))
        {
            smoke.WaitingFor("notification submission");
            if (await app.NotifyAsync("Sharpite", "CI submission check") == NotificationResult.Unavailable)
            {
                // The disposable hosted runner may refuse even the independent Windows SDK
                // tray registration probe. Exercise the unavailable result instead of claiming
                // native submission succeeded. Other failures remain strict.
                if (!args.Contains("--native-notification-unavailable"))
                    throw new InvalidOperationException("Windows rejected the notification.");
                Console.WriteLine("OK: notification reported unavailable after native shell refused registration");
            }
            else Console.WriteLine("OK: Windows accepted a notification without a configured tray");
        }
        if (args.Contains("--test-clipboard"))
        {
            smoke.WaitingFor("the Unicode clipboard round trip");
            // Only used on disposable CI desktops. Never inspect preexisting clipboard data.
            const string example = "Sharpite · ÅÄÖ · 日本語";
            await app.WriteClipboardTextAsync(example);
            var copied = await app.ReadClipboardTextAsync();
            await app.ClearClipboardAsync();
            if (copied != example || !string.IsNullOrEmpty(await app.ReadClipboardTextAsync()))
                throw new InvalidOperationException("The clipboard did not round trip or clear.");
            Console.WriteLine("OK: native Unicode clipboard round trip and clear");
        }
        if (args.Contains("--test-snap"))
        {
            smoke.WaitingFor("the native Snap target and both window icons");
            if (await Task.Run(Console.ReadLine).WaitAsync(app.Stopping) != "verified")
                throw new InvalidOperationException("The native Snap probe did not confirm the window.");
        }
    }

    private void OpenPreview()
    {
        var transient = app.OpenWindow("transient", window => window.Navigate("/?transient"));
        transient.Closed += () => transientClosed.TrySetResult();
        transient.Close();
        app.OpenWindow("preview", window =>
            window.Title("Sharpite preview").Size(750, 540).Navigate("/?preview")
                .AllowDesktop(DesktopAccess.WindowManagement));
    }

    private async Task CheckRoutingAsync(SmokeTest smoke)
    {
        var preview = app.GetWindow("preview");
        smoke.WaitingFor("the transient window to close");
        await transientClosed.Task.WaitAsync(app.Stopping);
        smoke.WaitingFor("both windows to report their event counts");
        await app.BroadcastAsync(new Pulse("All"));
        await preview.EmitAsync(new Pulse("Preview"));
        var states = await Task.WhenAll(
            app.MainWindow.RequestAsync(new GetPulseState()),
            preview.RequestAsync(new GetPulseState()));
        if (states[0] != "2:All" || states[1] != "2:Preview")
            throw new InvalidOperationException("The main and preview windows received incorrect events.");
        Console.WriteLine("OK: independent subscriptions, targeted events and requests in two windows");
    }
}

/// <summary>A notification from the tray or a C# service.</summary>
/// <param name="Source">The origin of the action.</param>
public sealed record Pulse(string Source) : IEvent;
/// <summary>Ask the targeted window to return its current selection.</summary>
public sealed record GetSelection : IRequest<string>;

/// <summary>Read the event count and last source in a particular window.</summary>
public sealed record GetPulseState : IRequest<string>;
