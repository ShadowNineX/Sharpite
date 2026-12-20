using System.Diagnostics;
using System.Globalization;
using System.Text.RegularExpressions;
using Sharpite;
using Sharpite.Samples;

const string identity = "com.sharpite.PortalProbe";
if (Environment.GetEnvironmentVariable("SHARPITE_PORTAL_TEST_APP") != identity)
    throw new InvalidOperationException("Run the generated consumer using the isolated portal test launcher.");
var bus = Environment.GetEnvironmentVariable("SHARPITE_PORTAL_TEST_BUS");
var display = Environment.GetEnvironmentVariable("SHARPITE_PORTAL_TEST_DISPLAY");
if (string.IsNullOrEmpty(bus) || bus != Environment.GetEnvironmentVariable("DBUS_SESSION_BUS_ADDRESS") ||
    string.IsNullOrEmpty(display) || display != Environment.GetEnvironmentVariable("DISPLAY"))
    throw new InvalidOperationException("The generated consumer requires the fixture's private display and bus.");

using var app = SharpiteApp.CreateBuilder(args).Identity(identity, "Shortcut portal probe")
    .CaptureFrontendErrors().MainWindow(w => w.AllowDesktop(DesktopAccess.Shortcuts)).Build();
Environment.ExitCode = 1;
using var smoke = new SmokeTest(TimeProvider.System, 24, error =>
{
    if (error is null)
    {
        Environment.ExitCode = 0;
        Console.WriteLine("PASS: generated WebKitGTK shortcut registration, abort, batch rollback, release and revocation.");
    }
    else Console.Error.WriteLine(error);
    app.Quit();
});
PortalProbe.Smoke = smoke;
app.WindowReady += window => { if (window.Name == "main") smoke.Begin("WebKitGTK shortcut bridge"); };
app.Run();

/// <summary>Controls only the test service on the private bus.</summary>
public static class PortalProbe
{
    internal static SmokeTest Smoke = null!;

    /// <summary>Configures the next fixture response.</summary>
    [JsFunction] public static async Task Plan(string mode) => await RunFixture("ConfigureNext", mode);
    /// <summary>Asks the isolated service to emit a fixture edge.</summary>
    [JsFunction] public static async Task Pulse(string action) => await RunFixture("Signal", action);
    /// <summary>Reads operation counts from the isolated service.</summary>
    [JsFunction]
    public static async Task<int[]> InspectFixture() =>
        Regex.Matches(await RunFixture("Inspect"), @"uint32 ([0-9]+)")
            .Select(match => int.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture)).ToArray();
    /// <summary>Records the terminal fixture result.</summary>
    [JsFunction] public static void Finish(string? error) { if (error is null) Smoke.Pass(); else Smoke.Fail(error); }
    /// <summary>Records a fixture checkpoint.</summary>
    [JsFunction] public static void Checkpoint(string name) { Console.WriteLine(name); Smoke.WaitingFor(name); }

    private static async Task<string> RunFixture(string method, params string[] arguments)
    {
        var start = new ProcessStartInfo("gdbus")
        {
            UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true
        };
        string[] command = ["call", "--session", "--timeout", "3", "--dest", "org.freedesktop.portal.Desktop",
            "--object-path", "/org/freedesktop/portal/desktop", "--method", "org.sharpite.tests.GlobalShortcuts." + method];
        foreach (var argument in command.Concat(arguments)) start.ArgumentList.Add(argument);
        using var process = Process.Start(start) ?? throw new InvalidOperationException("Could not start fixture gdbus client.");
        var output = process.StandardOutput.ReadToEndAsync();
        var errors = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();
        if (process.ExitCode != 0) throw new InvalidOperationException(await errors);
        return await output;
    }
}
