# StarterProject

Run `bun install --cwd frontend` once, then `dotnet run` from this directory. The desktop app starts Vite and the Razor host together. Keep `@sharpite/vite` and `@sharpite/razor-interop` at the same version as the Sharpite NuGet packages.

The first row uses `WebIsland` in `backend/App.razor` to host the components registered in `frontend/src/main.ts`. The second row renders `backend/Counter.razor` from React, Vue and Svelte. Each parent supplies a value and receives a callback on click. To keep only one framework, remove the other components, registrations, HTML containers and dependencies.

Edit `frontend/src/` to try Vite hot reload. C# and Razor edits restart the host. Run `bun run --cwd frontend check` to check the TypeScript and Svelte files. Use `dotnet publish -c Release` for a managed build with embedded assets.
