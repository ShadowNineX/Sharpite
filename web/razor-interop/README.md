# @sharpite/razor-interop

Mount Razor components inside React, Vue or Svelte, or host those frameworks inside a Razor component. The starter shows props, callbacks, updates and remounts in both directions.

With the .NET 11 SDK, Node.js 24 and Bun installed, run

```sh
dotnet new install Sharpite.Templates
dotnet new sharpite -n MyApp --frontend razor-interop
cd MyApp
bun install --cwd frontend
dotnet run
```

For an existing app, match the versions of `Sharpite.Razor`, `@sharpite/vite` and `@sharpite/razor-interop`. Add the Vite plugin from `@sharpite/razor-interop/vite` alongside the Sharpite plugin. Import just the adapters you use from `@sharpite/razor-interop/react`, `@sharpite/razor-interop/vue` or `@sharpite/razor-interop/svelte`.

[Razor Interop guide](https://shadowninex.github.io/Sharpite/razor-interop/) · [Sharpite on GitHub](https://github.com/ShadowNineX/Sharpite)
