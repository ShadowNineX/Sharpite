using Sharpite;
using StarterProject.backend;

using var app = SharpiteApp.CreateBuilder(args)
    .MainWindow(window => window.Title("StarterProject").Size(940, 720))
    .UseRazor<App>(razor => razor.Export<Counter>("counter"))
    .Build();

app.Run();
