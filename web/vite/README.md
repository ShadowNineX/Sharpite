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

[Getting started](https://shadowninex.github.io/Sharpite/development/) · [Sharpite on GitHub](https://github.com/ShadowNineX/Sharpite)
