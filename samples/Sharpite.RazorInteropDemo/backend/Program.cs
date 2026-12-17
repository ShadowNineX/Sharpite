using Microsoft.Extensions.DependencyInjection;
using Sharpite;
using Sharpite.RazorInteropDemo.backend;

var builder = SharpiteApp.CreateBuilder(args)
    .Identity("org.sharpite.razorinterop", "Sharpite Razor Interop")
    .MainWindow(window => window.Title("Sharpite · Razor Interop").Size(940, 720))
    .UseRazor<App>(razor => razor
        .AddJsonContext(CounterJson.Default)
        .Export<Counter>("counter"));

if (args.Contains("--chromium"))
    builder.UseBackend(WebViewBackend.Chromium);

if (Demo.CheckNavigation)
    builder.MainWindow(window => window.Navigate("/?check-navigation"));

builder.Services.AddSingleton<Demo>();
using var app = builder.Build();
if (args.Contains("--smoke"))
{
    Environment.ExitCode = 1;
    _ = Task.Delay(TimeSpan.FromSeconds(30)).ContinueWith(_ => app.Quit());
}
app.Run();

/// <summary>Exposes the in-window integration check to the Razor Interop demo.</summary>
/// <param name="app">The current application.</param>
public sealed class Demo(SharpiteApp app)
{
    internal static bool CheckNavigation => IsSmokeTest() &&
        Environment.GetCommandLineArgs().Contains("--check-navigation");

    /// <summary>Checks whether the sample should run the six integration checks.</summary>
    [JsFunction]
    public static bool IsSmokeTest() => Environment.GetCommandLineArgs().Contains("--smoke");

    /// <summary>Reports the result of the integration checks and exits the test session.</summary>
    /// <param name="result">The success marker or a description of a failure.</param>
    [JsFunction]
    public void CompleteSmoke(string result)
    {
        if (!IsSmokeTest()) return;
        if (result == (CheckNavigation ? "ok:navigation" : "ok"))
        {
            if (CheckNavigation) Console.WriteLine("PASS: blocked child bridge, popup and cross-port redirect with a live Razor document.");
            Console.WriteLine("PASS: React, Vue and Svelte in Razor and Razor in each framework. Props, callbacks, updates and remounts passed.");
            Environment.ExitCode = 0;
        }
        else Console.Error.WriteLine($"FAIL: {result}");
        app.Quit();
    }
}
