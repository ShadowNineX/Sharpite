using Sharpite;

using var app = SharpiteApp.CreateBuilder(args)
#if (chromium)
    .UseBackend(WebViewBackend.Chromium)
#endif
    .Build();
app.Run();
