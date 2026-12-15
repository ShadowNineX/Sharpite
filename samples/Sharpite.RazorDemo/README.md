# Razor demo

This sample hosts an interactive Blazor component in a Sharpite window. Run it from the repository root with `dotnet run --project samples/Sharpite.RazorDemo` after building the platform native helper. Clicking the button updates the counter through the Blazor WebView transport.

`frontend/index.html` is the host page, and `frontend/App.razor` is the root component. The Razor project registers it with `UseRazor<App>()`.
