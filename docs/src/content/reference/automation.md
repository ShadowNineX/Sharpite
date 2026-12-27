# Test a desktop app

Use the [frontend mock](tooling.md#test-generated-bindings-without-a-window) for fast unit tests. Use the driver below to run your app in a native window and exercise generated bindings, the page and the native host together. These examples use the desktop Vite starter, Node.js 24 and matching Sharpite NuGet and npm packages.

## Enable a test build

In `backend/Program.cs`, add the conditional call between `Build()` and `app.Run()`.

```csharp
#if SHARPITE_AUTOMATION
app.EnableAutomation();
#endif
app.Run();
```

In `frontend/vite.config.ts`, pass the test entry point to the Sharpite plugin. Keep any framework plugins in place.

```ts
import { defineConfig } from 'vite';
import sharpite from '@sharpite/vite';

export default defineConfig({
  plugins: [sharpite({ automationEntry: '/test/automation.js' })],
});
```

Create `frontend/test/automation.js`. This module registers a request handler in each local page under test. The optional command map lets tests call specific service methods. Omit it if you only need DOM interactions.

```js
import { greet, requests } from '@sharpite/bindings';
import { createAutomationHandler } from '@sharpite/vite/automation';

requests.sharpiteAutomation.handle(createAutomationHandler({
  commands: { greet: name => greet(String(name)) },
}));
```

The MSBuild switch includes the driver source, request contract and Vite test entry in a desktop Debug build. An ordinary build omits them. The driver communicates through the child process's redirected standard input and output. It does not listen on a network port. Reserve standard input for the driver. Use a disposable app profile with test data and avoid signing in to real services.

## Run a native window test

Create `frontend/test/window.test.mjs`.

```js
import assert from 'node:assert/strict';
import test from 'node:test';
import { launchApp } from '@sharpite/vite/driver';

test('submits the greeting form', async () => {
  const app = await launchApp('bin/Debug/net11.0/MyApp');
  try {
    const info = await app.call('app_info');
    assert.ok(info.windows.includes('main'));
    await app.call('keyboard_type', { selector: '#name', text: 'Ada', clear: true });
    await app.call('mouse_click', { selector: '#greet' });
    await app.call('wait_for', { selector: '#result', text: 'Hello, Ada!' });
    const [result] = await app.call('dom_query', { selector: '#result' });
    assert.equal(result.text, 'Hello, Ada!');
    const greeting = await app.call('call_bound_method', { method: 'greet', args: ['Mila'] });
    assert.equal(greeting, 'Hello, Mila!');
  } finally {
    await app.close();
  }
});
```

Change `MyApp` to the name of your app executable. The driver adds `.exe` automatically on Windows. Run these commands from the app directory. The driver uses the built assets, so you can leave the Vite dev server stopped.

```sh
bun install --cwd frontend
dotnet build -c Debug -p:SharpiteAutomation=true
node --test frontend/test/window.test.mjs
```

Use the same commands in CI on an interactive Windows or macOS runner. On a Linux runner with WebKitGTK, D-Bus and Xvfb, run the final command inside a display session.

```sh
dbus-run-session -- xvfb-run -a -s '-screen 0 1280x1024x24 -noreset' node --test frontend/test/window.test.mjs
```

Use `launchApp(path, args, timeoutMs)` to pass app arguments or change the 35-second timeout. The driver closes the app on timeout. A test failure should still run `close()` in a `finally` block. To return to normal development, run `dotnet build` without the switch. Release, Native AOT and publish operations reject automation with `SHARPITE014`. Rebuild a clean Debug output before using `publish --no-build`.

## Use WebDriver on Windows

For standard WebDriver tests against the Windows WebView2 backend, [Microsoft Edge WebDriver](https://learn.microsoft.com/en-us/microsoft-edge/webview2/how-to/webdriver) can launch an app that opens one WebView2 immediately. Install a driver matching the WebView2 Runtime used by the app. In Selenium, set `EdgeOptions.UseWebView = true` and `EdgeOptions.BinaryLocation` to the app executable before creating the `EdgeDriver`. Configure a disposable WebView2 user data folder with [`webviewOptions`](https://learn.microsoft.com/en-us/microsoft-edge/webdriver/capabilities-edge-options#webviewoptions-object), use a dedicated test app and test data, and close the session after the test. WebDriver controls the web document; native dialogs and other native UI need separate automation.

This is a separate path from the Sharpite test driver above: it does not require `EnableAutomation()` or `SharpiteAutomation=true`. Edge WebDriver launches the app with debugging enabled for its session, so use it only in a trusted, isolated test environment; don't expose the driver or debugger to other machines or use real profiles. Microsoft also documents an attach mode for apps that need native interaction before opening WebView2; that mode requires explicitly enabling a debugging port and is outside this single-window example.

Contributors can run the repository's isolated qualification with a locally supplied matching driver on a graphical Windows desktop:

```powershell
pwsh ./eng/test-windows-webdriver.ps1 -EdgeDriverPath C:/tools/msedgedriver.exe
```

The probe builds a disposable app under `artifacts/`, creates a WebDriver session, checks a trusted click and a generated binding call, and closes the session. Pass `-RuntimeIdentifier win-x86`, `win-x64`, or `win-arm64` to publish a self-contained test app for that architecture. The driver executable must itself run on the test machine; its architecture and the app's architecture are separate choices.

## Qualify WebDriver on Linux

The repository includes an opt-in WebKitGTK WebDriver qualification for a single local window. Install a `WebKitWebDriver` compatible with the installed WebKitGTK 4.1 runtime, the Linux build prerequisites, and Python 3. On a graphical Linux desktop, run:

```sh
bash ./eng/test-linux-webdriver.sh /path/to/WebKitWebDriver
```

The script builds a separate debug native adapter with the default-off `linux-webdriver-test` feature, creates an isolated app and XDG profile under `artifacts/`, and starts a local-only WebDriver service. It verifies a trusted click, a generated binding call, and session teardown. The adapter enables WebKit automation only when `SHARPITE_LINUX_WEBDRIVER=1`; normal adapters do not include this test feature. Do not ship the test adapter or expose its driver service to untrusted clients. This fixture covers one window and the system WebKitGTK backend; it is not the standard build or publish workflow.

## Select tools and windows

| Tool | Example arguments |
| --- | --- |
| `app_info`, `windows_list` | `{}` returns the runtime and window names, or a list of native window states |
| `window_control` | `{ window: 'preview', action: 'resize', width: 640, height: 480 }` |
| `dom_query`, `dom_html`, `screenshot_dom` | `{ selector: '#result' }` returns matches, markup or a structural snapshot |
| `mouse_move`, `mouse_click`, `mouse_drag`, `mouse_scroll` | Use a CSS `selector`, a destination selector `to` for drag, or deltas `x` and `y` for scrolling |
| `keyboard_type`, `keyboard_press` | Supply `text` or `key` and the target `selector` |
| `wait_for` | `{ selector: '#result', text: 'Ready', timeoutMs: 3000 }` |
| `call_bound_method` | `{ method: 'greet', args: ['Ada'] }` invokes a registered test callback |
| `emit_event`, `wait_for_event` | Supply an explicitly registered event `name` and an optional `payload` for emission or `timeoutMs` for waiting |

Window-specific calls default to `main`. Pass `window` to target another local window. The page handler uses synthetic DOM events. Native dialogs, trusted keyboard input and pixel rendering need separate checks. A structural snapshot contains DOM data. Treat that data as private and untrusted.

`mouse_drag` sends HTML drag events with a shared `DataTransfer` in compatible webviews. A target must call `preventDefault()` on `dragover` to accept a drop. Check the returned `started` and `dropped` flags. A canceled `beforeinput` prevents `keyboard_type` from changing the value.

## Wait for an application event

Expose only specific callbacks in the page handler. For example, to observe your page's `changed` event and simulate it during a test, add this property to the options passed to `createAutomationHandler`.

```js
events: {
  changed: {
    emit: payload => window.dispatchEvent(new CustomEvent('changed', { detail: payload })),
    subscribe(receive) {
      const onChange = event => receive(event.detail);
      window.addEventListener('changed', onChange);
      return () => window.removeEventListener('changed', onChange);
    },
  },
},
```

Omit `emit` for observation only. The handler unsubscribes after the first event, timeout or cancellation through the optional handler `signal`. Start the wait before issuing the action in your Node test.

```js
const [change] = await Promise.all([
  app.call('wait_for_event', { name: 'changed', timeoutMs: 3000 }),
  app.call('emit_event', { name: 'changed', payload: { count: 42 } }),
]);
assert.deepEqual(change, { count: 42 });
```

The session permits up to 16 simultaneous waits. Both wait tools respect the handler's `maxWaitMs` limit, which defaults to 10 seconds and can be raised to 25 seconds. The native page request times out after 30 seconds. Keep the driver timeout longer than the page request.

## Connect an MCP client

For a local test session, create `frontend/test/mcp.mjs`. Select the smallest set of tools you need. This example allows inspection and waiting.

```js
import { launchApp, serveMcp } from '@sharpite/vite/driver';

const app = await launchApp('bin/Debug/net11.0/MyApp');
await serveMcp(app, ['windows_list', 'dom_query', 'wait_for']);
```

Build the automation configuration first. Configure your MCP client to launch `node frontend/test/mcp.mjs` with the app directory as its working directory and stdio transport. The server implements the [2025-11-25 MCP tools protocol](https://modelcontextprotocol.io/specification/2025-11-25/server/tools). Disconnecting closes the app. Each session launches its own process.

Tools can expose visible data and change application state. Only use a trusted client. Review which windows and callbacks can act on test data before enabling control tools. `window_control` includes the ability to close windows and open developer tools. `call_bound_method` exposes every callback you put in the command map. There is no general script evaluation tool.
