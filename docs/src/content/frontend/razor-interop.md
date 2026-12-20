# Razor Interop with React, Vue and Svelte

Combine Razor, React, Vue and Svelte in one window. The Razor Interop starter shows how data and events move in both directions. The top row mounts React, Vue and Svelte inside a Razor component. The bottom row mounts a Razor component inside each framework. The parent owns the count. The child receives a value and sends an event back on click. Unmounting and remounting keeps the parent's count.

## Start a Razor Interop app

With the [.NET 11 SDK and a webview](../getting-started/development.md#desktop-requirements), Node.js 24 and Bun installed, create the app from NuGet.org. Skip the first command if you have the templates.

```sh
dotnet new install Sharpite.Templates
dotnet new sharpite -n MyApp --frontend razor-interop
cd MyApp
bun install --cwd frontend
dotnet run
```

Debug runs the Vite development server. Frontend edits use Vite HMR. Edits to C# or Razor restart the app. A managed `dotnet publish -c Release` embeds the Vite bundle by default.

Edit `frontend/src/interop/` for the React, Vue and Svelte integrations, or `frontend/src/styles/app.css` for the frontend styles. The template includes `@using Sharpite` in `backend/_Imports.razor` so Razor recognizes `WebIsland` in your own namespace.

## Add interop to an existing app

For an existing app, use `Microsoft.NET.Sdk.Razor` with `TargetFramework` set to `net11.0` and `SharpiteFrontend` set to `Vite`. Keep your [Windows Release settings](../reference/publishing.md#windows-desktop-executables). The default layout puts Razor components in `backend/` and the Vite project in `frontend/`. You can [customize both folders](../getting-started/development.md#choose-your-folders). Add both `Sharpite` and `Sharpite.Razor` at matching versions.

For Vite 8, run these commands inside `frontend/`. Match the plugin versions to your Sharpite NuGet packages.

```sh
bun add --dev --exact @sharpite/vite@SHARPITE_VERSION
bun add --exact @sharpite/razor-interop@SHARPITE_VERSION
```

The framework adapters have optional peer dependencies. Install just the framework and build plugins you use.

```ts
// frontend/vite.config.ts
import { defineConfig } from 'vite';
import sharpite from '@sharpite/vite';
import razorInterop from '@sharpite/razor-interop/vite';

export default defineConfig({ plugins: [sharpite(), razorInterop()] });
```

The Razor Interop plugin injects the matching Blazor WebView script with automatic startup disabled. Add a `<base href="/">`, an empty `<div id="app"></div>` for your Razor root, and a module script for the frontend entry point. Call `await startRazorInterop(...)` once per document before rendering any JavaScript owners. The Vite plugin and the Razor package supply the startup files in development and production. Avoid adding another Blazor script or calling `Blazor.start()` yourself.

## Razor inside JavaScript

Export each Razor component by name. A JavaScript-owned page can use `builder.UseRazor(razor => razor.Export<Counter>("counter"))` without a fixed root. For a page that also has a Razor root, use the generic overload.

```csharp
var builder = SharpiteApp.CreateBuilder(args)
    .UseRazor<App>(razor => razor.Export<Counter>("counter"));

using var app = builder.Build();
app.Run();
```

The [sample Razor counter](../../../../samples/Sharpite.RazorInteropDemo/backend/Counter.razor) declares `[Parameter] public int Value` and `[Parameter] public EventCallback<int> Selected`. Supply a TypeScript contract for those parameters. Component prop types are authored alongside your UI. The generated `@sharpite/bindings` still covers service calls and events.

```tsx
import { startRazorInterop } from '@sharpite/razor-interop';
import { razorComponent } from '@sharpite/razor-interop/react';
import { useState } from 'react';

interface Props {
  value: number;
  selected: (value: number) => void;
}

const Counter = razorComponent<Props>('counter');

function Owner() {
  const [value, setValue] = useState(0);
  return <Counter value={value} selected={setValue} />;
}

await startRazorInterop();
// Render <Owner /> into an element outside the Razor root.
```

| Framework | Adapter for a Razor export | Working example |
| --- | --- | --- |
| React 19 | `razorComponent<Props>('counter')` creates a React component | [React owner](../../../../samples/Sharpite.RazorInteropDemo/frontend/src/react.tsx) |
| Vue 3 | `razorDirective<Props>('counter')` creates a Vue directive | [Vue owner](../../../../samples/Sharpite.RazorInteropDemo/frontend/src/vue.ts) |
| Svelte 5 | `razorAction<Props>('counter')` creates a Svelte action | [Svelte owner](../../../../samples/Sharpite.RazorInteropDemo/frontend/src/Owner.svelte) |

The adapters mount on an empty element, forward updated parameters and dispose when the framework removes the element. In plain TypeScript, `mountRazor<Props>(element, 'counter', props)` returns a handle. Await `handle.ready`, call `await handle.update(nextProps)` with the full contract, then `await handle.dispose()` on removal. Disposal is idempotent and can start even before the initial mount completes.

## JavaScript inside Razor

Register a component under a stable name at startup. The React and Vue adapters take a render function. The Svelte adapter takes a component that accepts a readable `state` store and an `emit` function.

```tsx
import { startRazorInterop } from '@sharpite/razor-interop';
import { reactComponent } from '@sharpite/razor-interop/react';

const Increment = reactComponent<{ value: number }, number>(({ value }, emit) =>
  <button onClick={() => emit(value + 1)}>{value}</button>
);

await startRazorInterop({ Increment });
```

Use the matching name in a Razor component. `TProps` and `TEvent` describe the JSON payload in each direction. Blazor serializes the record's `Value` as `value`.

```razor
@using Sharpite

<WebIsland Name="Increment" TProps="CounterProps" Props="@(new CounterProps(count))"
           TEvent="int" OnEvent="value => count = value" />

@code {
    private int count;
    private sealed record CounterProps(int Value);
}
```

See the [Razor owner](../../../../samples/Sharpite.RazorInteropDemo/backend/App.razor), [Vue render function](../../../../samples/Sharpite.RazorInteropDemo/frontend/src/vue.ts) and [Svelte component](../../../../samples/Sharpite.RazorInteropDemo/frontend/src/Counter.svelte). For a custom integration, implement `WebComponent<Props, Event>`. The function receives an empty element, initial props and a typed asynchronous emitter. Return an object with `update(nextProps)` and `dispose()` methods. Each framework controls only the contents of its own element.

## Native AOT and custom payloads

In the [Native AOT preview](../reference/publishing.md#interactive-razor-preview), register the types that Blazor sends to JavaScript or reads back. This includes custom `WebIsland` props, event payloads and `IJSRuntime` results. Sharpite handles the underlying WebView messages automatically. Regular Sharpite service bindings still generate their own JSON metadata.

For the example above, move `CounterProps` out of the component into `backend/CounterJson.cs`. Use the same namespace as your components.

```csharp
using System.Text.Json.Serialization;

namespace MyApp.Components;

internal sealed record CounterProps(int Value);

[JsonSerializable(typeof(CounterProps))]
internal sealed partial class CounterJson : JsonSerializerContext;
```

In `Program.cs`, import `MyApp.Components` and register the context alongside the exported counter.

```csharp
builder.UseRazor<App>(razor => razor
    .AddJsonContext(CounterJson.Default)
    .Export<Counter>("counter"));
```

Add a `[JsonSerializable(typeof(...))]` attribute for each additional payload type. Each app has its own registrations. If several contexts describe the same type, the first one wins.

## Boundaries

- Use trusted local UI code. The Razor renderer runs in the application process with access to registered services. Remote pages never receive a Razor host, even when individual generated bridge calls are allowed. Validate incoming event data before using it for sensitive operations.
- The adapters use the [Blazor dynamic root APIs](https://learn.microsoft.com/en-us/aspnet/core/blazor/components/js-spa-frameworks?view=aspnetcore-11.0). Pass JSON-compatible props and typed callbacks. Render fragments, framework-specific DOM objects and arbitrary C# delegates cannot cross this boundary.
