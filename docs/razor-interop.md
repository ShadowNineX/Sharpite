# Razor Interop with React, Vue and Svelte

[Sharpite.RazorInteropDemo](../samples/Sharpite.RazorInteropDemo) runs six interactive counters in one desktop window. The top row mounts React, Vue and Svelte inside a Razor component. The bottom row mounts a Razor component inside each framework. The parent owns the count. The child receives a value and sends an event back on click. Unmounting and remounting keeps the parent's count.

## Run the demo

Start from a checkout with the .NET 11 SDK, Bun, Node and the [native System adapter](building.md) built for your machine. Run these commands from the repository root.

```sh
bun install --cwd web --frozen-lockfile
bun run --cwd web build
bun install --cwd samples/Sharpite.RazorInteropDemo/frontend --frozen-lockfile
dotnet run --project samples/Sharpite.RazorInteropDemo
```

Debug runs the Vite development server. Frontend edits use Vite HMR. Edits to C# or Razor restart the app. A managed Release publish embeds the Vite bundle by default.

```sh
dotnet publish samples/Sharpite.RazorInteropDemo -c Release
pwsh -File eng/test-razor-interop.ps1
```

The test builds the app, runs the TypeScript and Svelte checks, opens a desktop window and exits automatically. It checks initial props, one callback per click, updates without replacing the child, removal, stale clicks and remounts in all six directions. Use `dotnet run --project samples/Sharpite.RazorInteropDemo -- --smoke` to run the same interactions through Vite. With a matching Chromium bundle already built, use `pwsh -File eng/test-razor-interop.ps1 -Chromium`.

## Start a Razor Interop app

After [installing the templates](nuget.md), choose `dotnet new sharpite -n MyApp --frontend razor-interop --no-restore` and restore with the local feed. Run `bun install --cwd frontend` inside the generated project. The template includes `@using Sharpite` in `backend/_Imports.razor` so Razor recognizes `WebIsland` in your own namespace.

For an existing app, use `Microsoft.NET.Sdk.Razor` with `TargetFramework` set to `net11.0`, `OutputType` set to `Exe` and `SharpiteFrontend` set to `Vite`. Keep Razor components in `backend/` and the Vite project in `frontend/`. See the [sample project](../samples/Sharpite.RazorInteropDemo/Sharpite.RazorInteropDemo.csproj) for repository references. NuGet consumers should reference both `Sharpite` and `Sharpite.Razor` at matching versions and omit both source imports.

Use `@sharpite/vite` and `@sharpite/razor-interop` with Vite 8. The framework adapters are separate imports with optional peers. Install just the framework and build plugins you use. This checkout uses local Bun file dependencies. To try the packages outside the checkout, run `bun pm --cwd web/razor-interop pack` and `bun pm --cwd web/vite pack` after the web build and install those archives with Bun in your frontend.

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

The [sample Razor counter](../samples/Sharpite.RazorInteropDemo/backend/Counter.razor) declares `[Parameter] public int Value` and `[Parameter] public EventCallback<int> Selected`. Supply a TypeScript contract for those parameters. Component prop types are authored alongside your UI. The generated `@sharpite/bindings` still covers service calls and events.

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
| React 19 | `razorComponent<Props>('counter')` creates a React component | [React owner](../samples/Sharpite.RazorInteropDemo/frontend/src/react.tsx) |
| Vue 3 | `razorDirective<Props>('counter')` creates a Vue directive | [Vue owner](../samples/Sharpite.RazorInteropDemo/frontend/src/vue.ts) |
| Svelte 5 | `razorAction<Props>('counter')` creates a Svelte action | [Svelte owner](../samples/Sharpite.RazorInteropDemo/frontend/src/Owner.svelte) |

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

See the [Razor owner](../samples/Sharpite.RazorInteropDemo/backend/App.razor), [Vue render function](../samples/Sharpite.RazorInteropDemo/frontend/src/vue.ts) and [Svelte component](../samples/Sharpite.RazorInteropDemo/frontend/src/Counter.svelte). For a custom integration, implement `WebComponent<Props, Event>`. The function receives an empty element, initial props and a typed asynchronous emitter. Return an object with `update(nextProps)` and `dispose()` methods. Each framework controls only the contents of its own element.

## Boundaries

- Use trusted local UI code. The Razor renderer runs in the application process with access to registered services. Remote pages never receive a Razor host, even when individual generated bridge calls are allowed. Validate incoming event data before using it for sensitive operations.
- The adapters use the [Blazor dynamic root APIs](https://learn.microsoft.com/en-us/aspnet/core/blazor/components/js-spa-frameworks?view=aspnetcore-11.0). Pass JSON-compatible props and typed callbacks. Render fragments, framework-specific DOM objects and arbitrary C# delegates cannot cross this boundary.
- Use managed publishing for Razor Interop apps. The existing [Razor Native AOT probe](plan.md) failed on Windows. Desktop runtime support follows the selected backend. A Chromium run requires its own bundle, while System remains the default.
