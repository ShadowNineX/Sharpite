using Sharpite;
using StarterNamespace.Components;

using var app = SharpiteApp.CreateBuilder(args)
#if (chromium)
    .UseBackend(WebViewBackend.Chromium)
#endif
    .MainWindow(window => window.Title("StarterProject").Size(940, 720))
    .UseRazor<App>(razor => razor
        .AddJsonContext(CounterJson.Default)
        .Export<Counter>("counter"))
    .Build();

app.Run();
