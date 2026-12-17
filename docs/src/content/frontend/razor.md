# Interactive Razor components

Build a desktop UI with `.razor` components and C# event handlers. The components run in the desktop process. The Razor starter needs the [.NET 11 SDK and a desktop webview](../getting-started/development.md#desktop-requirements). You can build and run it without a JavaScript toolchain.

## Run the counter

```sh
dotnet new install Sharpite.Templates
dotnet new sharpite -n Counter --frontend razor
cd Counter
dotnet run
```

Click **Clicked 0 times** and watch the count change. Edit `frontend/App.razor` to change the component. Saving Razor or C# restarts the app and resets component state. CSS changes reload the page.

## Inject a C# service

To make the counter show the time of the last click, replace `backend/Program.cs` in the Counter project with this code. If you chose a different project name, use the component namespace from `frontend/_Imports.razor`.

```csharp
using Counter.Components;
using Microsoft.Extensions.DependencyInjection;
using Sharpite;

var builder = SharpiteApp.CreateBuilder(args).UseRazor<App>();
builder.Services.AddSingleton(TimeProvider.System);

using var app = builder.Build();
app.Run();
```

Replace `frontend/App.razor` with the component below. `@inject` resolves the service directly from the app. You only need [JavaScript bindings](bindings.md) when a script also needs to call C#.

```razor
@inject System.TimeProvider Clock

<h1>Counter</h1>
<button @onclick="Increment">Clicks (@count)</button>
@if (lastClick is not null)
{
    <p>Last click at @lastClick</p>
}

@code {
    private int count;
    private string? lastClick;

    private void Increment()
    {
        count++;
        lastClick = Clock.GetLocalNow().ToString("T");
    }
}
```

## How the component mounts

`UseRazor<App>()` mounts the root component at `#app` in each connected local document. Keep the matching element, base URL and Blazor WebView startup script in `frontend/index.html`. If you change the element's ID to `counter`, use `UseRazor<App>("#counter")`. Remote pages never receive a Razor host.

For an existing project, use `Microsoft.NET.Sdk.Razor`, target `net11.0`, set `SharpiteFrontend` to `Razor` and reference matching versions of `Sharpite` and `Sharpite.Razor`. Compare the [starter project](../../../../templates/content/razor/StarterProject.csproj) and [host page](../../../../templates/content/razor/frontend/index.html) with your app.

## Publish or combine frameworks

Use `dotnet publish -c Release` for a managed desktop build. The current source build also supports a [Native AOT preview](../reference/publishing.md#interactive-razor-preview) for interactive Razor. Keep managed publishing on NuGet 0.1.5.

If you need Vue, React or Svelte components on the same page, choose [Razor Interop](razor-interop.md). That starter adds Vite and puts the Razor components in `backend/`.
