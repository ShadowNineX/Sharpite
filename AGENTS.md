# Repository Guidelines

## Project Structure

- `src/Sharpite/` hosts the desktop runtime. Sibling projects provide Razor integration, the CLI, and the binding generator. `src/Sharpite.Build/` contains MSBuild targets and default icons.
- `native/` contains the Windows, Linux, and macOS webview adapters and optional Chromium host. `web/` contains the TypeScript bridge, framework adapters, Vite plugin, and obfuscator.
- `samples/` has four demos, each with a C# `backend/` and a `frontend/` for UI code and assets. Keep starter projects in `templates/content/`.
- `eng/` holds build and integration scripts. Keep generated output in `artifacts/` and `web/dist/` out of commits.
- App guides live in `docs/src/content/`. Use `docs/contributors/` for framework build and test instructions. Keep planning, architecture and agent notes in [docs/ai/](docs/ai/README.md) as plain Markdown outside the public search index.

## Build and Local Development

Use the .NET 11 SDK specified in `global.json`, PowerShell 7.3+, Bun 1.4.5, and Node.js 24. See [README.md](README.md#run-the-demos-from-source) for platform prerequisites. Run commands from the repository root.

- `pwsh ./eng/build.ps1` installs locked dependencies, builds the web and native components, and compiles `Sharpite.slnx`.
- `dotnet run --project samples/Sharpite.Demo -- --no-tray` launches the HTML demo and exits when the window closes.
- `pwsh ./eng/build.ps1 -Test -Pack` runs type checks, automated tests, desktop smoke tests, and package verification. Linux needs a graphical session or Xvfb with D-Bus.

## Coding Style and Naming

Use four spaces in C#, file-scoped namespaces, PascalCase for types and methods, and camelCase for fields and locals. Document public APIs with XML comments. The build treats missing documentation as an error.

Use two spaces, single quotes, and strict typing in TypeScript. When changing host-to-page messages, keep `Envelope` in `src/Sharpite/Document.cs` and the TypeBox schema in `web/runtime/protocol.ts` in sync.

## Testing

Add xUnit v3 cases to `tests/Sharpite.Tests/` or `tests/Generator/`. Use `*Tests.cs` and descriptive method names such as `ConcurrentLaunchesReachOnePrimary`. After building, run `dotnet test --solution Sharpite.slnx --no-build`.

Place Vitest cases beside the code in `*.test.ts`. Run `bun run --cwd web check` for type checking and `bun run --cwd web test` to rebuild and test. No coverage percentage is enforced.

## Commits and Pull Requests

Use imperative commit subjects such as “Enable native Snap Layouts in standalone Windows builds”. In PRs, explain the behavior change, link related issues, and list platforms and checks run. Include screenshots for visible UI changes.
