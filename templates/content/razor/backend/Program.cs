using Sharpite;
using StarterNamespace.Components;

var builder = SharpiteApp.CreateBuilder(args);
#if (chromium)
builder.UseBackend(WebViewBackend.Chromium);
#endif
builder.UseRazor<App>();
using var app = builder.Build();
app.Run();
