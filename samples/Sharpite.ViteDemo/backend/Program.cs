using Microsoft.Extensions.DependencyInjection;
using Sharpite;
using Sharpite.Samples;

var builder = SharpiteApp.CreateBuilder(args)
    .UseBackend(args.Contains("--chromium") ? WebViewBackend.Chromium : WebViewBackend.System);
builder.Services.AddSingleton<TestSession>();
SmokeTest.Run(builder, args, 15, "Vite and generated TypeScript client");

/// <summary>Confirms the generated Vite client can reach the app.</summary>
/// <param name="app">The desktop host running this demo.</param>
public sealed class TestSession(SharpiteApp app)
{
    /// <summary>Start the check when the Vite module has attached its click handler.</summary>
    [JsFunction]
    public bool IsSmokeTest() =>
        app.Services.GetService<SmokeTest>()?.Begin("the Vite button to render its greeting") == true;

    /// <summary>Finish an automated test if the client returns the expected greeting.</summary>
    /// <param name="text">The greeting returned by the generated client.</param>
    [JsFunction]
    public void Confirm(string text)
    {
        if (app.Services.GetService<SmokeTest>() is not { } smoke) return;
        if (text == "Hello, Vite!") smoke.Pass();
        else smoke.Fail("The Vite page did not display Hello, Vite! after the click.");
    }
}

/// <summary>Simple functions exported to the Vite page.</summary>
public static class Greetings
{
    /// <summary>Build a greeting for the supplied name.</summary>
    /// <param name="name">Name from the page.</param>
    /// <returns>A personalized greeting.</returns>
    [JsFunction]
    public static string Greet(string name) => $"Hello, {name}!";
}
