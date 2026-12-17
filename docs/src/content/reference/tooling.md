# Development tools

[Create an app](../getting-started/development.md) and run it with `dotnet run`. For diagnostics and dedicated commands, install the optional [Sharpite.Cli](https://www.nuget.org/packages/Sharpite.Cli) tool once.

```sh
dotnet tool install --global Sharpite.Cli
```

From your app directory, check the project and start a Debug session.

```sh
sharpite doctor
sharpite dev
```

Run `sharpite --help` for the command list, `sharpite bindings --help` for command options or `sharpite --version` for the installed version. Pass application arguments after `--` to preserve flags such as `--help`.

Use `--project` with a directory containing one C# project or a specific `.csproj` file. Quote paths and app arguments that contain spaces.

```sh
sharpite doctor --project "My App"
sharpite dev --project "My App" -- "first argument"
```

## Fix a setup problem

Run `sharpite doctor` from your app folder. Outside a project, it checks only the host. For a solution with several apps, use `sharpite doctor --project path/to/MyApp.csproj`.

| Failed check | What to do |
| --- | --- |
| .NET SDK | Run `dotnet --list-sdks` and check that .NET 11 is installed. Check `global.json` in the project or a parent folder if the CLI chooses another version. |
| Windows webview | Install the [WebView2 Evergreen Runtime](https://developer.microsoft.com/microsoft-edge/webview2/). |
| Linux webview | Install [GTK 3 and WebKitGTK](../getting-started/development.md#desktop-requirements). Start the app from a graphical session. |
| Frontend | Check that your project has `frontend/index.html`. |
| Vite dependencies | Install Node.js 24 and Bun, then run `bun install --cwd frontend` from the directory containing the project file. |

HTML and Razor projects skip Node.js and Bun checks. After fixing a missing prerequisite, run `sharpite doctor` again, then `dotnet run`.

For scripts, exit code `0` means the checks passed, `1` means a check failed, `2` means invalid arguments or project selection, and `130` indicates cancellation.

## Keep editor types current

Use one of these workflows per app.

| During development | Command |
| --- | --- |
| Launch the app and refresh bindings on C# edits | `dotnet run` or `sharpite dev` |
| Generate bindings once, including before the first Vite dependency install | `sharpite bindings` or `dotnet build -t:SharpiteBindings` |
| Edit contracts without opening a desktop window or starting Vite | `sharpite bindings --watch` |

Saving a C# or Razor file triggers a refresh. Restart the session if you change the frontend mode, target framework, app entry point or files outside the project tree.

After changing an export, check `obj/Sharpite/types/bindings.d.ts` for the editor declaration. The generated JavaScript lives next to the per-build declarations under `obj/Debug/net11.0/sharpite/` with default settings. Import the client from `@sharpite/bindings` in Vite or `/sharpite/bindings.js` in plain HTML. A binding refresh checks export contracts. Run `dotnet build` for the full C# compilation.

## Recover from a failed build

- **SHARPITE002** reports a binding generator failure. For a duplicate export, follow the two source locations and rename or exclude one method. A rejected contract keeps the last successful editor declarations. Save a correction to retry in watch mode.
- **SHARPITE003** reports frontend packaging failure. Check the preceding Vite or asset message and run `sharpite doctor --project <path>`. For a Vite app, install dependencies from the app directory with `bun install --cwd frontend`.
- **SHARPITE010** means the Chromium runtime is unavailable for your target. Check the [supported platforms and package reference](../desktop/chromium.md#add-chromium-to-an-existing-app), then run `dotnet restore`.
- **C# compiler errors** retain their code and source location. During a Debug rebuild, correct the error and save a watched file to restart the app. A restart loses in-memory state. If the initial build failed before the watcher started, rerun the original command.

Stop the watcher with Ctrl+C. A normal app exit propagates its exit code through the development session.

## Set a build-time icon

Set `SharpiteIcon` in the project inside a `PropertyGroup`.

```xml
<PropertyGroup>
  <SharpiteIcon>assets/app.ico</SharpiteIcon>
</PropertyGroup>
```

An explicit SDK `ApplicationIcon` or `Win32Resource` takes precedence. Without a custom icon, Sharpite uses its green S logo. Rebuild the app to update its executable icon.
