using Sharpite;
using Sharpite.RazorDemo.frontend;

var smoke = args.Contains("--smoke");
// Include asset status codes, navigation order and frontend errors in the CI log.
if (smoke) Environment.SetEnvironmentVariable("SHARPITE_TRACE", "1");

var builder = SharpiteApp.CreateBuilder(args)
    .UseBackend(args.Contains("--chromium") ? WebViewBackend.Chromium : WebViewBackend.System);
builder.UseRazor<App>();
builder.MainWindow(window => window.Title("Sharpite Razor demo"));
using var app = builder.Build();
if (smoke)
{
    Environment.ExitCode = 1;
    _ = Task.Delay(TimeSpan.FromSeconds(15)).ContinueWith(_ =>
    {
        if (Environment.ExitCode == 0) return;
        Console.Error.WriteLine("Razor smoke test timed out after 15 seconds waiting for the counter to rerender.");
        app.Quit();
    });
}
app.Run();
