# StarterProject

Run `bun install --cwd frontend` once and `dotnet run` from this directory. Sharpite starts Vite and the desktop host together. Edit the App component or `frontend/src/main.ts` to try hot module replacement. Change `Greet` in `backend/Program.cs` to trigger a backend restart.

Import generated methods from `@sharpite/bindings`. Run `dotnet build -t:SharpiteBindings` to refresh editor types without launching, then `bun run --cwd frontend check` to type-check. Keep the matching plugin archive in `frontend/vendor/` in source control.
