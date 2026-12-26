# Run Sharpite services in a browser

Use the optional `Sharpite.WebHost` package to serve packaged HTML or Vite assets and generated services from an authenticated ASP.NET Core app. The server runs without a window or a desktop session. For an ordinary desktop app that only needs an HTTP origin, see [localhost assets](localhost.md).

## Configure the host

Reference `Sharpite` and `Sharpite.WebHost` at the same version in the server executable. Framework-dependent installations need the ASP.NET Core 11 shared runtime. Keep the desktop project unchanged if you ship separate binaries. Use your existing ASP.NET Core authentication setup, such as a browser session maintained by a secure HTTP-only cookie. Give the app its own origin.

The following example assumes your application already has a sign-in flow using the default cookie scheme. Configure a real login endpoint and authorization policy before deployment. An unauthenticated request must never receive the app or its bridge.

```csharp
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Sharpite;

var web = WebApplication.CreateBuilder(args);
web.Services.AddAuthentication(CookieAuthenticationDefaults.AuthenticationScheme)
    .AddCookie(options => options.LoginPath = "/account/login");
web.Services.AddAuthorization();

var services = SharpiteApp.CreateBuilder(args)
    .Expose<Greeting, Greeting>();
web.Services.AddSharpiteServer(services, new Uri("https://notes.example.com"),
    "greeting.hello", "changed");

var host = web.Build();
host.UseAuthentication();
host.UseAuthorization();
// Map your account endpoints here, including /account/login.
host.MapSharpite();
await host.RunAsync();

public sealed record Changed(string Value) : IEvent;

public sealed class Greeting(BrowserClient client)
{
    public string Hello()
    {
        var text = $"Hello, {client.User.Identity?.Name}";
        client.Emit(new Changed(text));
        return text;
    }
}
```

The ASP.NET Core host owns the listener, authentication and route policies. Sharpite starts and stops the application services registered on the separate Sharpite builder. A scoped service gets one instance per browser document. `BrowserClient.User` is the principal authenticated at the WebSocket handshake. `Emit` targets only that document and only when it subscribed to the granted event. Avoid storing a client in a singleton.

## Load the generated client

Load the browser bridge first in `frontend/index.html`. Use a separate script file because the default policy blocks inline scripts.

```html
<!doctype html>
<meta charset="utf-8">
<title>Greeting</title>
<output></output>
<script src="/_sharpite/browser.js"></script>
<script type="module" src="/main.js"></script>
```

In `frontend/main.js`, call the same generated service as a desktop page.

```js
import { events, greeting } from './sharpite/bindings.js';

const output = document.querySelector('output');
events.changed.on(change => { output.textContent = change.value; });
await greeting.hello();
```

For Vite, import from `@sharpite/bindings` and keep the bridge script at the root URL shown above. Publish with `dotnet publish -c Release`. Run the resulting server with its configured HTTPS endpoint. Sharpite serves the packaged files directly. The native dev launcher, Razor WebView integration, desktop asset middleware and custom resource schemes do not participate in this server.

## Set the access boundary

- List the exact generated wire names for permitted calls and events. Omitting all names denies all calls and events. The generated declarations may describe additional methods, which the server still rejects. Native window and desktop bindings are unavailable.
- Configure the [ASP.NET Core listener](https://learn.microsoft.com/en-us/aspnet/core/fundamentals/servers/kestrel/endpoints) separately. Sharpite checks the configured origin against the request scheme, host and port. The WebSocket at `/_sharpite/socket` must also send the exact browser origin. Plain HTTP requires loopback on both ends and is intended for local development.
- Do not configure a public static file handler for the packaged frontend. Map the server at the origin root. For a reverse proxy, forward WebSocket upgrades and restore the public scheme and host only from explicitly trusted proxies before authentication. See [Microsoft's proxy guidance](https://learn.microsoft.com/en-us/aspnet/core/host-and-deploy/proxy-load-balancer).
- The connection lasts up to 30 minutes or the authentication ticket's earlier expiry when reported by the host. A logout or authorization change elsewhere does not automatically revoke an established connection. Recheck sensitive permissions on each operation, close the page on sign-out and reload to reconnect. No calls replay after a disconnect.
- The browser sends UTF-8 JSON text messages up to 2,000,000 bytes. Keep transfers small. Shutdown or loss of the connection cancels active calls and retires the document scope. Use cancellation tokens for long-running services.

The [installed server fixture](../../../../eng/test-installed-server.ps1) checks authentication, generated events, denied calls, clean disconnect and shutdown. Its in-memory authentication handler is for tests only.
