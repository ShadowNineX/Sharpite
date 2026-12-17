using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Rendering;
using Microsoft.JSInterop;

namespace Sharpite;

/// <summary>Mounts a registered JavaScript component in a dedicated element and keeps its props in sync.</summary>
/// <typeparam name="TProps">The JSON-serializable props passed to the JavaScript component.</typeparam>
/// <typeparam name="TEvent">The JSON-serializable payload sent back to Razor.</typeparam>
public sealed class WebIsland<TProps, TEvent> : ComponentBase, IAsyncDisposable
{
    private readonly SemaphoreSlim operations = new(1, 1);
    private ElementReference element;
    private DotNetObjectReference<WebIsland<TProps, TEvent>>? callback;
    private IJSObjectReference? module;
    private IJSObjectReference? instance;
    private string? mountedName;
    private bool disposed;

    [Inject] private IJSRuntime JS { get; set; } = null!;

    /// <summary>Gets or sets the component name registered with startRazorInterop.</summary>
    [Parameter, EditorRequired] public string Name { get; set; } = "";

    /// <summary>Gets or sets the component props, serialized using Blazor's JSON conventions.</summary>
    [Parameter, EditorRequired] public TProps Props { get; set; } = default!;

    /// <summary>Gets or sets the callback for events from this component instance.</summary>
    [Parameter] public EventCallback<TEvent> OnEvent { get; set; }

    /// <inheritdoc />
    protected override void BuildRenderTree(RenderTreeBuilder builder)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(Name);
        builder.OpenElement(0, "div");
        builder.AddElementReferenceCapture(1, reference => element = reference);
        builder.CloseElement();
    }

    /// <inheritdoc />
    protected override async Task OnAfterRenderAsync(bool firstRender)
    {
        await operations.WaitAsync();
        try
        {
            if (disposed) return;
            if (instance is not null && mountedName == Name)
            {
                await instance.InvokeVoidAsync("update", Props);
                return;
            }

            await UnmountAsync();
            module ??= await JS.InvokeAsync<IJSObjectReference>("import", "./_framework/sharpite.razor-interop.js");
            if (disposed) return;
            mountedName = Name;
            callback = DotNetObjectReference.Create(this);
            instance = await module.InvokeAsync<IJSObjectReference>("mount", element, Name, Props, callback);
        }
        catch (JSDisconnectedException) { }
        finally
        {
            operations.Release();
        }
    }

    /// <summary>Forwards a typed event from the mounted component to its Razor owner.</summary>
    /// <param name="value">The event payload.</param>
    /// <returns>A task completed when the Razor handler finishes.</returns>
    [JSInvokable]
    public Task DispatchAsync(TEvent value) =>
        disposed || (mountedName is not null && mountedName != Name) ? Task.CompletedTask : OnEvent.InvokeAsync(value);

    private async ValueTask UnmountAsync()
    {
        var current = instance;
        instance = null;
        try
        {
            if (current is not null) await current.InvokeVoidAsync("dispose");
        }
        catch (JSDisconnectedException) { }
        finally
        {
            callback?.Dispose();
            callback = null;
            if (current is not null) await current.DisposeAsync();
        }
    }

    /// <summary>Releases the frontend instance, its event callback and its module reference.</summary>
    /// <returns>A task completed after all active interop operations finish.</returns>
    public async ValueTask DisposeAsync()
    {
        if (disposed) return;
        disposed = true;
        await operations.WaitAsync();
        try
        {
            try { await UnmountAsync(); }
            finally
            {
                if (module is not null) await module.DisposeAsync();
            }
        }
        catch (JSDisconnectedException) { }
        finally { operations.Release(); }
    }
}
