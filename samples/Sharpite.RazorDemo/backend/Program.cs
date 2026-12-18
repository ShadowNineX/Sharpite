using Microsoft.Extensions.DependencyInjection;
using Sharpite;
using Sharpite.RazorDemo;
using Sharpite.RazorDemo.frontend;

var smoke = args.Contains("--smoke");
// Include asset status codes, navigation order and frontend errors in the CI log.
if (smoke) Environment.SetEnvironmentVariable("SHARPITE_TRACE", "1");

var builder = SharpiteApp.CreateBuilder(args)
    .UseBackend(args.Contains("--chromium") ? WebViewBackend.Chromium : WebViewBackend.System);
builder.UseRazor<App>();
builder.MainWindow(window => window.Title("Sharpite Razor demo"));
if (smoke)
{
    builder.Services.AddSingleton(services =>
    {
        var desktop = services.GetRequiredService<SharpiteApp>();
        return new CounterSmoke(TimeProvider.System, error =>
        {
            if (error is null)
            {
                Console.WriteLine("PASS: Razor component rendered, received a DOM click and rerendered");
                Environment.ExitCode = 0;
            }
            else Console.Error.WriteLine($"Razor smoke test failed ({desktop.Backend}): {error}");
            desktop.Quit();
        });
    });
}
using var app = builder.Build();
if (smoke)
{
    Environment.ExitCode = 1;
    var counter = app.Services.GetRequiredService<CounterSmoke>();
    app.WindowReady += _ => counter.PageLoaded();
    app.Error += error => counter.Fail($"{error.Source}: {error.Message}");
}
app.Run();
