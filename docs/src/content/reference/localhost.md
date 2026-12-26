# Serve packaged assets over localhost

`UseLocalhost()` is an opt-in way to load packaged desktop pages from an HTTP origin. It can help a frontend that requires an ordinary HTTP origin. The default Sharpite asset origin remains the better choice for most apps. [Tauri's localhost plugin documentation](https://v2.tauri.app/plugin/localhost/) also describes the risks of exposing assets through a local server.

**Treat every frontend asset as public.** Any process on the computer can connect to the loopback port and read packaged files while the app runs. Do not put credentials, private data or other secrets in frontend assets. The port is not a credential, and browser request checks do not authenticate local processes.

Add the optional package at the same version as `Sharpite`.

```sh
dotnet package add Sharpite.WebHost
```

Enable it when building the app.

```csharp
using Sharpite;

using var app = SharpiteApp.CreateBuilder(args)
    .UseLocalhost()
    .Build();
app.Run();
```

The host binds a dynamically selected port on IPv4 `127.0.0.1` for the app's lifetime. It serves packaged assets with `GET` and `HEAD`. The usual native bridge handles generated calls. The port can change between launches, so use app storage for durable data. Sharpite separates the webview profile from ordinary desktop windows. This mode requires macOS 14 or newer for named WKWebView profiles.

The server checks the request host, any supplied `Origin`, and browser fetch metadata. It sends a same-origin resource policy and does not grant CORS access. Its content security policy restricts resources to the app origin and disallows workers, frames and objects. Use external local scripts. Service workers are unsupported. These checks depend on the browser sending and enforcing the relevant headers.

Localhost mode requires packaged local pages. It cannot be combined with a development server, remote windows, Razor, asset middleware, custom resource schemes or the built-in updater. Launch the built app directly. Framework-dependent deployment needs the ASP.NET Core 11 shared runtime. Self-contained publishing includes its runtime dependencies.
