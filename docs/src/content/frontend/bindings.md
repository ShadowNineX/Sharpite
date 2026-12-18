# Call between C# and JavaScript

Sharpite generates a JavaScript client and TypeScript declarations from your C# exports. Use a method for an operation, a request when C# needs an answer from a page, and an event to notify subscribers.

## Choose between JsFunction and Expose

Start with **`[JsFunction]`** for a standalone operation. Choose **`.Expose<IGreeter, Greeter>()`** when several methods belong together or the implementation needs constructor dependencies. Both generate [typed results](#return-typed-values) and support [declared errors](#handle-a-declared-error).

| What you have | What to use in C# | Call from JavaScript or TypeScript |
| --- | --- | --- |
| A public static helper | Put `[JsFunction]` on `Greet`. No registration is needed. | `await greet(name)` |
| A new service | Use `.Expose<IGreeter, Greeter>()` to register and expose it. | `await greeter.greet(name)` |
| A service already registered with dependency injection (DI) | Use `.Expose<IGreeter>()` to keep your [factory and lifetime](../getting-started/development.md#choose-the-service-lifetime). | `await greeter.greet(name)` |

**Use one approach per operation.** Exposing `IGreeter` groups its public instance methods under `greeter`. Adding `[JsFunction]` to `IGreeter.Greet` also exports a top-level `greet`. If you use `[JsFunction]` on an instance method, register the method's declaring type with DI so Sharpite can resolve it.

Keep internal helpers off the interface. Use `[JsIgnore]` on an interface method to omit it, `[JsName("welcome")]` on a method to rename it, or `[JsName("greetings")]` on the interface to rename the group. Registering a service in `builder.Services` alone keeps it [private to C#](../getting-started/security.md#limit-calls-into-c).

## Import the client

The [HTML starter](../getting-started/index.md#follow-the-call) imports `greet` from `/sharpite/bindings.js`. For Vite, React, Vue and Svelte, import the same function from the virtual module.

```ts
import { greet } from '@sharpite/bindings';

const message = await greet('Alex');
```

After you [switch the starter to a service](../getting-started/development.md#register-a-service), import the group and call its method instead.

```ts
import { greeter } from '@sharpite/bindings';

const message = await greeter.greet('Alex');
```

For a client you can import by relative path, [export the bindings to a directory](../reference/tooling.md#export-bindings-to-a-directory).

## Optional arguments

Give a C# parameter a default value to let callers omit it. A nullable parameter such as `string? accountId` still requires an argument until you supply a default.

```csharp
[JsFunction]
public static string Launch(string id, string? accountId = null) =>
    accountId is null ? id : $"{id}/{accountId}";
```

The generated signature is `launch(id: string, accountId?: string | null): Promise<string>`. These calls also work on methods registered through `.Expose<T>()`.

```ts
import { launch } from '@sharpite/bindings';

await launch('editor');
await launch('editor', null);
await launch('editor', 'work');
```

Omitting a parameter or passing `undefined` uses the C# default. Passing `null` supplies an explicit null. Use `undefined` to skip an optional argument when supplying a later one. Sharpite supplies `CancellationToken` parameters itself.

On 0.1.6 and earlier, pass every argument explicitly. Optional arguments require Sharpite 0.1.7 or later. After upgrading the app's `Sharpite` package, rebuild the project to refresh the client and dispatcher together.

## Make a round trip

| What you need | C# | Page |
| --- | --- | --- |
| Ask one window for a value | `window.RequestAsync(...)` | `requests.getTitle.handle(...)` |
| Notify one window | `window.EmitAsync(...)` | `events.titleRead.on(...)` |
| Notify all subscribed windows | `app.BroadcastAsync(...)` | `events.titleRead.on(...)` |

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

## Return typed values

Return the value from C# directly. Sharpite handles JSON on the wire and generates the client from your method signature.

| C# return type | TypeScript call result |
| --- | --- |
| `bool` or `Task<bool>` | `Promise<boolean>` |
| `string?` | `Promise<string \| null>` |
| `List<string>` | `Promise<Array<string>>` |
| `Task<Server[]>` for `record Server(string Name, bool Online)` | `Promise<Array<{ name: string; online: boolean }>>` |
| `JsonElement` | `Promise<unknown>` |

A method that returns a serialized string gives the client a string. Prefer one method per operation when the return shape varies by command. Use `JsonElement` for genuinely dynamic data and narrow it before reading fields. Sharpite represents `long`, `ulong` and `decimal` as strings to preserve precision.

## Handle a declared error

Add a public, sealed exception for a failure the page can handle. Declare it on each exported method that can report it. For `Expose<IService, Service>()`, put the attribute on the interface method.

```csharp
using Sharpite;

namespace MyApp;

public sealed record FieldIssue(string Field);

public sealed class ValidationError(string field)
    : JsException<FieldIssue>("required", "Enter a name.", new FieldIssue(field));

public static class Profiles
{
    [JsFunction, JsThrows<ValidationError>]
    public static bool CanSave(string name)
    {
        if (string.IsNullOrWhiteSpace(name)) throw new ValidationError("name");
        return true;
    }
}
```

The generated client rejects the promise with a `ValidationError` instance. Use `instanceof` to narrow the caught value. TypeScript then knows the shape of `details`.

```ts
import { canSave, ValidationError } from '@sharpite/bindings';

try {
  const allowed = await canSave('');
  console.log(allowed);
} catch (error) {
  if (!(error instanceof ValidationError)) throw error;
  console.log(error.code, error.message, error.details.field);
}
```

Derive from `JsException` without a type parameter when you only need a code and message. A method can declare several errors. Unexpected exceptions still reject with `call_failed`. Sharpite sends only the declared class name, code, message and details. Keep secrets out of those fields, including when you [grant a remote origin access](../getting-started/security.md).

## Manage subscriptions

In a component, save the functions returned by `on` and `handle`. Call them when the component unmounts. For a single notification, use `once`. Its return value cancels the subscription if the event hasn't arrived yet.

```ts
import { events } from '@sharpite/bindings';

const cancel = events.titleRead.once(({ title }) => console.log(title));
```

## Keep types current

Run `dotnet build -t:SharpiteBindings` to refresh editor types without starting the app. A duplicate export reports both C# locations. Give each method, event and request a distinct name. Use simple JSON records for data that crosses the boundary. See [development tools](../reference/tooling.md) for watch mode and diagnostics.
