# Call between C# and JavaScript

Sharpite generates a JavaScript client and TypeScript declarations from your C# exports. Use a method for an operation, a request when C# needs an answer from a page, and an event to notify subscribers.

| What you need | C# | Page |
| --- | --- | --- |
| Run C# from a button | `[JsFunction]` or `Expose<T>()` | `await greet(name)` |
| Ask one window for a value | `window.RequestAsync(...)` | `requests.getTitle.handle(...)` |
| Notify one window | `window.EmitAsync(...)` | `events.titleRead.on(...)` |
| Notify all subscribed windows | `app.BroadcastAsync(...)` | `events.titleRead.on(...)` |

## Import the client

The [HTML starter](../getting-started/index.md#follow-the-call) imports `greet` from `/sharpite/bindings.js`. For Vite, React, Vue and Svelte, import the same function from the virtual module.

```ts
import { greet } from '@sharpite/bindings';

const message = await greet('Alex');
```

Use `[JsFunction]` on a public static method for a single export. For services that need dependencies, [register an interface](../getting-started/development.md#register-a-service). Use `[JsIgnore]` to exclude a method or `[JsName("name")]` to choose a different name. Export only the operations your page needs.

For a client you can import by relative path, [export the bindings to a directory](../reference/tooling.md#export-bindings-to-a-directory).

## Make a round trip

Start with a new HTML app. Replace `backend/Program.cs` with the following code. The service asks the main window for its title and broadcasts the reply.

```csharp
using MyApp;
using Sharpite;

using var app = SharpiteApp.CreateBuilder(args)
    .Expose<IPageTools, PageTools>()
    .Build();
app.Run();
```

Add `backend/PageTools.cs`. Replace `MyApp` in both files with your project namespace.

```csharp
using Sharpite;

namespace MyApp;

/// <summary>Reads the title of the active document.</summary>
public sealed record GetTitle : IRequest<string>;

/// <summary>Reports the title returned by the page.</summary>
/// <param name="Title">The document title.</param>
public sealed record TitleRead(string Title) : IEvent;

/// <summary>Page operations available to JavaScript.</summary>
public interface IPageTools
{
    /// <summary>Read the current title and notify subscribed windows.</summary>
    Task ReadAsync();
}

internal sealed class PageTools(SharpiteApp app) : IPageTools
{
    public async Task ReadAsync()
    {
        var title = await app.MainWindow.RequestAsync(new GetTitle());
        await app.BroadcastAsync(new TitleRead(title));
    }
}
```

Replace `frontend/index.html` with a button and an output element.

```html
<!doctype html>
<html lang="en">
  <head><meta charset="utf-8"><title>My notebook</title></head>
  <body>
    <button id="read">Read title</button>
    <output id="result"></output>
    <script type="module" src="./main.js"></script>
  </body>
</html>
```

In `frontend/main.js`, register the request handler and event listener before making the first call.

```js
import { events, pageTools, requests } from '/sharpite/bindings.js';

const result = document.querySelector('#result');
const button = document.querySelector('#read');

requests.getTitle.handle(() => document.title);
events.titleRead.on(({ title }) => {
  if (result) result.textContent = 'C# received ' + title;
});

button?.addEventListener('click', async () => {
  await pageTools.read();
});
```

Run `dotnet run` and click **Read title**. The window displays **C# received My notebook**. Change the HTML title, save and try again. The generated client exposes `ReadAsync` as `read` and the C# property `Title` as `title`.

## Manage subscriptions

In a component, save the functions returned by `on` and `handle`. Call them when the component unmounts. For a single notification, use `once`. Its return value cancels the subscription if the event hasn't arrived yet.

```ts
import { events } from '@sharpite/bindings';

const cancel = events.titleRead.once(({ title }) => console.log(title));
```

## Keep types current

Run `dotnet build -t:SharpiteBindings` to refresh editor types without starting the app. A duplicate export reports both C# locations. Give each method, event and request a distinct name. Use simple JSON records for data that crosses the boundary. See [development tools](../reference/tooling.md) for watch mode and diagnostics.
