# StarterProject

From `FrontendDirectoryName/`, run `bun install` once, then `bun run dev` or `bun sharpite dev`. Run `bun sharpite doctor` to check your setup or `bun sharpite bindings` to refresh editor types.

From the project root, `dotnet run` starts the same session with Vite and the Razor host. Keep `@sharpite/vite`, `@sharpite/razor-interop` and the CLI script at the same version as the Sharpite NuGet packages.

To use `sharpite dev` directly, install the optional CLI with `dotnet tool install --global Sharpite.Cli`. Run `sharpite --version` to [check your setup](https://shadowninex.github.io/Sharpite/tooling/#command-not-found).

The first row uses `WebIsland` in `BackendDirectoryName/App.razor` to host the components registered in `FrontendDirectoryName/src/main.ts`. The second row renders `BackendDirectoryName/Counter.razor` from React, Vue and Svelte. Each parent supplies a value and receives a callback on click. To keep only one framework, remove the other components, registrations, HTML containers and dependencies.

Edit `FrontendDirectoryName/src/` to try Vite hot reload. C# and Razor edits restart the host. Run `bun run --cwd frontend check` to check the TypeScript and Svelte files. Use `dotnet publish -c Release` for a managed build with embedded assets.

For the [Native AOT preview](https://shadowninex.github.io/Sharpite/publishing/#interactive-razor-preview), publish with `-r win-x64 -p:PublishAot=true` on Windows or `-r linux-x64 -p:PublishAot=true` on Linux. Register custom props and event payloads in `BackendDirectoryName/CounterJson.cs`.

Windows Release builds use a native GUI window. The System backend publishes a single executable by default. Keep the `chromium/` directory alongside the app when using bundled Chromium.
