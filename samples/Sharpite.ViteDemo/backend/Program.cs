using Sharpite;

using Microsoft.Extensions.DependencyInjection;

var builder = SharpiteApp.CreateBuilder(args)
    .UseBackend(args.Contains("--chromium") ? WebViewBackend.Chromium : WebViewBackend.System);
builder.Services.AddSingleton<TestSession>();
using var app = builder.Build();
if (args.Contains("--smoke"))
{
    Environment.ExitCode = 1;
    _ = Task.Delay(TimeSpan.FromSeconds(15)).ContinueWith(_ => app.Quit());
}
app.Run();

/// <summary>Confirms the generated Vite client can reach the app.</summary>
/// <param name="app">The desktop host running this demo.</param>
public sealed class TestSession(SharpiteApp app)
{
    /// <summary>Finish an automated test if the client returns the expected greeting.</summary>
    /// <param name="text">The greeting returned by the generated client.</param>
    [JsFunction]
    public void Confirm(string text)
    {
        if (!Environment.GetCommandLineArgs().Contains("--smoke") || text != "Hello, Vite!") return;
        Environment.ExitCode = 0;
        Console.WriteLine("PASS: Vite and generated TypeScript client");
        app.Quit();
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
