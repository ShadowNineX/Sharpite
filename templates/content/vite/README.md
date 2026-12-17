# StarterProject

From `frontend/`, run `bun install` once, then `bun run dev` or `bun sharpite dev`. Run `bun sharpite doctor` to check your setup or `bun sharpite bindings` to refresh editor types.

From the project root, `dotnet run` starts the same session. Edit the App component or `frontend/src/main.ts` to try hot module replacement. Change `Greet` in `backend/Program.cs` to trigger a backend restart.

Import generated methods from `@sharpite/bindings`. Run `bun run check` in `frontend/` to type-check. Keep `@sharpite/vite` and the CLI script at the same version as the Sharpite NuGet package.
