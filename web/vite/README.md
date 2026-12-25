# @sharpite/vite

Use the C# methods in your Sharpite desktop app from TypeScript. The plugin resolves `@sharpite/bindings` and refreshes the generated client during development.

New Vite, Vue, React, Svelte and Razor Interop projects already include this plugin. To start a Vue app with .NET 11, Node.js 24 and Bun, run

```sh
dotnet new install Sharpite.Templates
dotnet new sharpite -n MyApp --frontend vue
cd MyApp
bun install --cwd frontend
dotnet run
```

In an existing Vite app, add `@sharpite/vite` as a development dependency at the same version as your Sharpite NuGet package. Add the plugin alongside your framework plugin in `frontend/vite.config.ts`.

```ts
import { defineConfig } from 'vite';
import sharpite from '@sharpite/vite';

export default defineConfig({ plugins: [sharpite()] });
```

Start the app with `dotnet run` from the project directory so Sharpite can generate the bindings and start Vite.

For frontend tests, run `bun sharpite bindings -o ./test/generated` from `frontend/`. Import your exported client and install a test host in a Node test or a browser without a native bridge.

```js
import assert from 'node:assert/strict';
import { mockSharpite } from '@sharpite/vite/testing';
import { greet } from './generated/bindings.js';

const host = mockSharpite({
  invoke({ name, args }) {
    if (name === 'greet') return 'Hello, ' + args[0];
    throw new Error('Unexpected call ' + name);
  },
});
try {
  assert.equal(await greet('Ada'), 'Hello, Ada');
} finally {
  host.dispose();
}
```

Keep the testing import in tests. See [testing generated bindings](https://shadowninex.github.io/Sharpite/tooling/#test-generated-bindings-without-a-window) for events, desktop fixtures and streams.

[Getting started](https://shadowninex.github.io/Sharpite/development/) · [Sharpite on GitHub](https://github.com/ShadowNineX/Sharpite)
