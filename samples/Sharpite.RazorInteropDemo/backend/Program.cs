using Microsoft.Extensions.DependencyInjection;
using Sharpite;
using Sharpite.RazorInteropDemo.backend;
using Sharpite.Samples;

var builder = SharpiteApp.CreateBuilder(args)
    .Identity("org.sharpite.razorinterop", "Sharpite Razor Interop")
    .MainWindow(window => window.Title("Sharpite · Razor Interop").Size(940, 720))
    .UseRazor<App>(razor => razor
        .AddJsonContext(CounterJson.Default)
        .Export<Counter>("counter"));

if (args.Contains("--chromium"))
    builder.UseBackend(WebViewBackend.Chromium);

if (args.Contains("--smoke") && args.Contains("--check-navigation"))
    builder.MainWindow(window => window.Navigate("/?check-navigation"));

builder.Services.AddSingleton<Demo>();
SmokeTest.Run(builder, args, 30, "React, Vue and Svelte in Razor and Razor in each framework. Props, callbacks, updates and remounts passed.");

/// <summary>Exposes the in-window integration check to the Razor Interop demo.</summary>
/// <param name="app">The current application.</param>
public sealed class Demo(SharpiteApp app)
{
    /// <summary>Checks whether the sample should run the six integration checks.</summary>
    [JsFunction]
    public bool IsSmokeTest()
    {
        if (app.Services.GetService<SmokeTest>() is not { } smoke) return false;
        smoke.Begin("the Razor and frontend components to mount and finish their checks");
        return true;
    }

    /// <summary>Reports the result of the integration checks and exits the test session.</summary>
    /// <param name="result">The success marker or a description of a failure.</param>
    [JsFunction]
    public void CompleteSmoke(string result)
    {
        if (app.Services.GetService<SmokeTest>() is not { } smoke) return;
        var navigation = app.GetInitialArguments().Contains("--check-navigation");
        if (result == (navigation ? "ok:navigation" : "ok"))
        {
            if (navigation) Console.WriteLine("OK: blocked child bridge, popup and cross-port redirect with a live Razor document.");
            smoke.Pass();
        }
        else smoke.Fail($"Razor interop reported {result}");
    }
}
