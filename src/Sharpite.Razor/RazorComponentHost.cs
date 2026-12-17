using System.Diagnostics.CodeAnalysis;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.AspNetCore.Components.WebView;

namespace Sharpite;

/// <summary>Connects a local window document to the Blazor renderer and its dispatcher.</summary>
internal sealed class RazorComponentHost : WebViewManager, IComponentHost
{
    private readonly Window window;

    public RazorComponentHost(Window window,
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.All)] Type? component, string selector,
        JSComponentConfigurationStore components)
        : base(window.Services, Dispatcher.CreateDefault(), window.BaseUri,
            new WindowFileProvider(window), components, "index.html")
    {
        this.window = window;
        if (component is not null)
            _ = ObserveAsync(Dispatcher.InvokeAsync(() => AddRootComponentAsync(component, selector, ParameterView.Empty)));
    }

    public void Receive(Uri uri, string message) =>
        _ = ObserveAsync(Dispatcher.InvokeAsync(() => MessageReceived(uri, message)));

    private static async Task ObserveAsync(Task operation)
    {
        try { await operation.ConfigureAwait(false); }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"Sharpite Razor failed to dispatch a component operation ({ex.GetType().Name}).");
            if (Diagnostics.Enabled) Console.Error.WriteLine(ex);
        }
    }

    protected override void SendMessage(string message) => window.SendComponentMessage(this, message);
    protected override void NavigateCore(Uri absoluteUri) => window.NavigateComponent(this, absoluteUri);
}
