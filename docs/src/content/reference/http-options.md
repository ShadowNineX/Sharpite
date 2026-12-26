# HTTP request options

Host-backed `desktop.http.fetch` uses the window's existing HTTP destination and method grants. A trusted app can also offer named proxies to that window:

```csharp
builder.MainWindow(window => window
    .AllowHttp("https://api.example.com/")
    .AllowHttpProxy("office", "http://127.0.0.1:8080"));
```

```ts
import { desktop } from './sharpite/bindings.js';

const response = await desktop.http.fetch('https://api.example.com/items', {
  proxy: 'office',
  connectTimeoutMs: 5000,
  timeoutMs: 30000,
});
```

`proxy` selects a name configured by the app; an unknown name is forbidden. Proxy addresses must be HTTP or HTTPS origins without credentials, paths, queries or fragments. The page cannot supply a proxy URL or proxy credentials. Proxy selection does not grant access to destinations: the existing HTTP allow and deny rules still apply to every redirect.

`connectTimeoutMs` must be an integer from 1 to 30,000 milliseconds. `timeoutMs` must be an integer from 1 to 120,000 milliseconds and applies to the request and response body. On expiry the host cancels the request. The bridge's existing per-operation inactivity deadline still applies. `signal` can cancel a fetch independently. Omit these options to retain the default connection and request behavior. These options apply to fetch; file transfer and WebSocket options are unchanged.

`maxRedirections` limits followed redirects to an integer from 0 to 10. Zero returns the first redirect response when `redirect` is `follow`; exceeding a positive limit fails the request. Each followed destination must satisfy the HTTP grants. The usual `redirect: 'manual'` and `redirect: 'error'` behaviors take precedence.
