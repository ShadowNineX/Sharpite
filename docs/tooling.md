# Development tools

Start with the [local preview setup](development.md#install-the-local-preview). From your app directory, run the checks before starting a Debug session.

```sh
sharpite doctor
sharpite dev
```

The CLI uses System.CommandLine. Run `sharpite --help` for the command list, `sharpite bindings --help` for command options or `sharpite --version` for the installed version. The `dev` command forwards SDK arguments to `dotnet run`. Pass application arguments after `--` to preserve flags such as `--help`.

Use `--project` with a directory containing one C# project or a specific `.csproj` file. Quote paths and app arguments that contain spaces.

```sh
sharpite doctor --project "My App"
sharpite dev --project "My App" -- "first argument"
```

## What doctor checks

`sharpite doctor` runs the host checks alone when the current directory has no C# project. Inside an app it also evaluates `SharpiteFrontend` with MSBuild and checks `frontend/index.html`. Use a trusted project, just as you would for `dotnet build`. The command does not restore packages, run a build, start the app or change system settings.

| Check | What passes |
| --- | --- |
| .NET | `dotnet --list-sdks` includes the .NET 11 SDK and the project directory selects an SDK of version 11 or later. If SDK selection fails, check `global.json` in the project and parent directories. |
| Windows | The [WebView2 Evergreen runtime version](https://learn.microsoft.com/en-us/microsoft-edge/webview2/concepts/distribution#detect-if-a-webview2-runtime-is-already-installed) is registered for the machine or current user. The check reads both installation locations as needed. |
| Linux | The loader can open GTK 3 and WebKitGTK 4.1 and find their entry points. Missing `DISPLAY` and `WAYLAND_DISPLAY` produce a warning so a headless build can still pass. |
| macOS | The system WebKit framework loads and exports the WKWebView class. macOS runtime qualification is still pending. |
| Vite projects | Bun and a [Vite 7 compatible Node.js version](https://v7.vite.dev/guide/) are available. The project has a package manifest and local Vite, plugin and dev runner files. Run `bun install --cwd frontend` in the app directory if dependencies are missing. |

HTML and Razor projects skip Node.js and Bun checks. Probes for external commands time out after 15 seconds each. Exit code `0` means the checked prerequisites passed, `1` indicates a failed check, `2` indicates invalid arguments or an ambiguous or missing project, and `130` indicates cancellation. The CLI itself requires the .NET 11 runtime to start.

These are prerequisite checks. Use a [desktop smoke test](desktop-review.md) to verify window creation, rendering, interaction and native adapter compatibility.

## Keep editor types current

Use one of these workflows per app.

| During development | Command |
| --- | --- |
| Launch the app and refresh bindings on C# edits | `dotnet run` or `sharpite dev` |
| Generate bindings once, including before the first Vite dependency install | `sharpite bindings` or `dotnet build -t:SharpiteBindings` |
| Edit contracts without opening a desktop window or starting Vite | `sharpite bindings --watch` |

The watchers observe `.cs`, `.razor`, `.razor.css`, `.csproj`, `.props` and `.targets` inside the project directory. They coalesce editor saves and ignore `bin`, `obj`, `dist`, `artifacts`, `.git` and `node_modules`. Restart the session after changing the frontend mode, target framework, app entry point or files outside the project tree.

After changing an export, check `obj/Sharpite/types/bindings.d.ts` for the editor declaration. The generated JavaScript lives next to the per-build declarations under `obj/Debug/net11.0/sharpite/` with default settings. Import the client from `@sharpite/bindings` in Vite or `/sharpite/bindings.js` in plain HTML. A binding refresh checks export contracts. Run `dotnet build` for the full C# compilation.

## Recover from a failed build

- **SHARPITE002** reports a binding generator failure. For a duplicate export, follow the two source locations and rename or exclude one method. A rejected contract keeps the last successful editor declarations. Save a correction to retry in watch mode.
- **SHARPITE003** reports frontend packaging failure. Check the preceding Vite or asset message and run `sharpite doctor --project <path>`. For a Vite app, install dependencies from the app directory with `bun install --cwd frontend`.
- **C# compiler errors** retain their code and source location. During a Debug rebuild, correct the error and save a watched file to restart the app. A restart loses in-memory state. If the initial build failed before the watcher started, rerun the original command.

Stop the watcher with Ctrl+C. A normal app exit propagates its exit code through the development session.

## Set a build-time icon

Set `SharpiteIcon` in the project before any explicit import of `Sharpite.targets`.

```xml
<PropertyGroup>
  <SharpiteIcon>assets/app.ico</SharpiteIcon>
</PropertyGroup>
```

An explicit SDK `ApplicationIcon` or `Win32Resource` takes precedence. Without a custom icon, Sharpite uses its green S logo. Rebuild the app to update its executable icon.

## Run the regression checks

After a Debug solution build and the demo dependency install, run `pwsh -NoProfile -File ./eng/test-doctor.ps1`. The script uses a temporary app under `artifacts/doctor`. It checks SDK selection, the host webview, all three demo frontends, missing Vite dependencies, icon precedence, binding refresh and recovery, and a headless Debug session with a compiler error, a correction and a nonzero app exit.
