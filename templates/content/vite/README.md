# StarterProject

From `FrontendDirectoryName/`, run `bun install` once, then `bun run dev` or `bun sharpite dev`. Run `bun sharpite doctor` to check your setup or `bun sharpite bindings` to refresh editor types.

From the project root, `dotnet run` starts the same session. Edit the App component or `FrontendDirectoryName/src/main.ts` to try hot module replacement. Change `Greet` in `BackendDirectoryName/Greetings.cs` to trigger a backend restart. Configure the window in `BackendDirectoryName/Program.cs`.

To use `sharpite dev` directly, install the optional CLI with `dotnet tool install --global Sharpite.Cli`. Run `sharpite --version` to [check your setup](https://shadowninex.github.io/Sharpite/tooling/#command-not-found).

Import generated methods from `@sharpite/bindings`. Run `bun run check` in `FrontendDirectoryName/` to type-check. Keep `@sharpite/vite` and the CLI script at the same version as the Sharpite NuGet package.

To export a client into another folder, run `dotnet build -t:SharpiteBindings -p:SharpiteBindingsDirectory=FrontendDirectoryName/bindings` with `-p:SharpiteBindingsFormat=ts` for TypeScript.

Windows Release builds use a native GUI window. The System backend publishes a single executable by default. Keep the `chromium/` directory alongside the app when using bundled Chromium.
