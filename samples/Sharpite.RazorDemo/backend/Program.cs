using Sharpite;
using Sharpite.RazorDemo.frontend;

var builder = SharpiteApp.CreateBuilder(args);
builder.UseRazor<App>();
builder.MainWindow(window => window.Title("Sharpite Razor demo"));
using var app = builder.Build();
if (args.Contains("--smoke"))
{
    Environment.ExitCode = 1;
    _ = Task.Delay(TimeSpan.FromSeconds(15)).ContinueWith(_ => app.Quit());
}
app.Run();
