using Sharpite;
using StarterProject.frontend;

var builder = SharpiteApp.CreateBuilder(args);
builder.UseRazor<App>();
using var app = builder.Build();
app.Run();
