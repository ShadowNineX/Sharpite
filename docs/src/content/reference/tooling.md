# Development tools

[Create an app](../getting-started/development.md) and run `dotnet run` from the folder containing its `.csproj`.

| Command | What you need |
| --- | --- |
| `dotnet new sharpite` | Install the project templates with `dotnet new install Sharpite.Templates`. |
| `bun sharpite dev` or `bun run dev` | Run `bun install` in a Vite-based starter's `frontend/` folder. |
| `sharpite dev` | [Install the global command](#use-the-global-command) to run it from any project subfolder. |
| `sharpite bundle deb` | Run on Linux with `dpkg-deb`, a published app and a [Debian manifest](publishing.md#package-for-debian-and-ubuntu). |
| `sharpite bundle rpm` | Run on Linux with `rpmbuild`, a published app and an [RPM manifest](publishing.md#package-for-fedora-with-rpm). |
| `sharpite bundle pacman` | Run on Linux with `makepkg`, a published app and an [Arch package manifest](publishing.md#package-for-arch-linux). |
| `sharpite bundle appimage` | Run on Linux with `linuxdeploy`, `appimagetool`, a type 2 runtime and an [AppImage manifest](publishing.md#package-an-appimage). |
| `sharpite bundle app` | Run on macOS or Linux with a macOS publish and an [app manifest](publishing.md#package-for-macos). |
| `sharpite bundle dmg` | Run on macOS with a completed [application bundle](publishing.md#package-for-macos). |
| `sharpite update sign` | Use a finished package, an HTTPS artifact URL and the signing key from your [release secret store](publishing.md#publish-a-signed-update-feed). |
| `sharpite update public-key` | Print the public PEM for the [key used to sign updates](publishing.md#publish-a-signed-update-feed). |

## Work from the frontend

In Vite, Vue, React, Svelte and Razor Interop projects, open `frontend/` and run

```sh
bun install
bun sharpite doctor
bun sharpite dev
```

You can also use `bun run dev`. Both commands start Vite and the desktop host. Stop the session with Ctrl+C. Use `bun sharpite bindings` to regenerate editor types or `bun sharpite bindings --watch` to keep them updated.

The `sharpite` script uses the .NET SDK to fetch the pinned CLI from NuGet on first use and cache it locally. No global tool installation is required. To add these commands to an older app, merge these entries into the `scripts` section of `frontend/package.json` and match the CLI version to the app's Sharpite version.

```json
{
  "dev": "dotnet run --project ..",
  "sharpite": "dotnet tool exec Sharpite.Cli@SHARPITE_VERSION --"
}
```

## Use the global command

With the .NET 11 SDK installed, run these commands from any directory. The first installs [Sharpite.Cli](https://www.nuget.org/packages/Sharpite.Cli) for your user account. The second verifies that your shell can find it.

```sh
dotnet tool install --global Sharpite.Cli
sharpite --version
```

Already installed? Stop any running `sharpite dev` or `sharpite bindings --watch` sessions before running `dotnet tool update --global Sharpite.Cli`. If the shell still says `sharpite` is not recognized, [check your PATH](#command-not-found).

From the project directory or any subfolder, including `frontend/` or `frontend/src/`, check the project and start a Debug session.

```sh
sharpite doctor
sharpite dev
```

Run `sharpite --help` for the command list, `sharpite bindings --help` for command options or `sharpite --version` for the installed version. Pass application arguments after `--` to preserve flags such as `--help`.

Sharpite searches the current folder and its parents for the nearest `.csproj`. It stops at a Git repository boundary. If the nearest folder contains several projects, select one with `--project`. An explicit path takes priority. Quote paths and app arguments that contain spaces.

```sh
sharpite doctor --project "My App"
sharpite dev --project "My App" -- "first argument"
```

## Command not found

If PowerShell says `The term 'sharpite' is not recognized` or your shell says `command not found`, run `dotnet tool list --global`. Look for `sharpite.cli` with the command `sharpite`. If it's missing, [install the CLI](#use-the-global-command). Installing the templates alone only enables `dotnet new sharpite`.

If the CLI is listed, open a fresh terminal. Restart your editor too if you use its integrated terminal. If the command still fails, add the [.NET tools directory](https://learn.microsoft.com/en-us/dotnet/core/tools/dotnet-tool-install#installation-locations) to your shell's `PATH`.

### Windows PowerShell

```powershell
$env:Path = "$env:USERPROFILE\.dotnet\tools;$env:Path"
Get-Command sharpite
sharpite --version
```

This fixes the current session. For future sessions, open **Edit environment variables for your account**, select **Path → Edit → New**, and add `%USERPROFILE%\.dotnet\tools`. Keep the existing entries and open a new terminal.

### Linux and macOS

```sh
export PATH="$HOME/.dotnet/tools:$PATH"
command -v sharpite
sharpite --version
```

To keep the change, add the `export` line to your shell's startup file, such as `~/.bashrc` for Bash or `~/.zshrc` for Zsh. Use a new terminal to run `sharpite doctor` in your app.

## Fix a setup problem

Run `sharpite doctor` from your app folder. Outside a project, it checks only the host. For a solution with several apps, use `sharpite doctor --project path/to/MyApp.csproj`.

| Failed check | What to do |
| --- | --- |
| .NET SDK | Run `dotnet --list-sdks` and check that .NET 11 is installed. Check `global.json` in the project or a parent folder if the CLI chooses another version. |
| Windows webview | Install the [WebView2 Evergreen Runtime](https://developer.microsoft.com/microsoft-edge/webview2/). |
| Linux webview | Install [GTK 3 and WebKitGTK](../getting-started/development.md#desktop-requirements). Start the app from a graphical session. |
| Frontend | Check for `index.html` in `frontend/` or the folder named by [SharpiteFrontendDirectory](../getting-started/development.md#choose-your-folders). |
| Vite dependencies | Install Node.js 24 and Bun, then run `bun install` in the frontend folder. |

HTML and Razor projects skip Node.js and Bun checks. Doctor checks the system webview even if your project selects Chromium. Verify [Chromium requirements](../desktop/chromium.md#desktop-requirements) separately. After fixing a missing prerequisite, run `sharpite doctor` again, then `dotnet run`.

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

## Export bindings to a directory

With Sharpite and the CLI at 0.1.4 or later, pass `-o` or `--output` to write an extra copy of the client. The global CLI resolves relative paths from your terminal's current directory. These examples start at the project root.

```sh
sharpite bindings -o ../shared/client
sharpite bindings -o ./frontend/src/generated --typescript
```

The first command writes `bindings.js` and `bindings.d.ts`. The second writes a single `bindings.ts`. In `frontend/src/main.ts`, use `import { greet } from './generated/bindings'`. From `frontend/`, run `bun sharpite bindings -o ./src/generated --typescript --watch` to keep it current while editing C#.

**Running from a nested folder?** Bun starts a package script in the folder containing `package.json`. From `frontend/src/`, both commands below target `frontend/src/generated/`. Choose the one that matches your setup.

```sh
sharpite bindings -o generated --typescript
bun sharpite bindings -o src/generated --typescript
```

`--ts` is shorthand for `--typescript`. With no configured output directory, `sharpite bindings --ts` writes to `bindings/` inside your frontend directory.

To refresh on every build, set the directory relative to the project file. Choose `ts` for TypeScript or `js` for JavaScript and declarations.

```xml
<PropertyGroup>
  <SharpiteBindingsDirectory>frontend/src/generated</SharpiteBindingsDirectory>
  <SharpiteBindingsFormat>ts</SharpiteBindingsFormat>
</PropertyGroup>
```

Use a separate directory for each format. Sharpite refuses to overwrite a hand-written client. The usual `@sharpite/bindings` and `/sharpite/bindings.js` imports still work.

## Recover from a failed build

- **SHARPITE002** reports a binding generator failure. For a duplicate export, follow the two source locations and rename or exclude one method. A rejected contract keeps the last successful editor declarations. Save a correction to retry in watch mode.
- **SHARPITE003** reports frontend packaging failure. Check the preceding Vite or asset message and run `sharpite doctor --project <path>`. For a Vite app, install dependencies from the app directory with `bun install --cwd frontend`.
- **SHARPITE010** means the Chromium runtime is unavailable for your target. Check the [supported platforms and package reference](../desktop/chromium.md#add-chromium-to-an-existing-app), then run `dotnet restore`.
- **C# compiler errors** retain their code and source location. During a Debug rebuild, correct the error and save a watched file to restart the app. A restart loses in-memory state. If the initial build failed before the watcher started, rerun the original command.

Stop the watcher with Ctrl+C. A normal app exit propagates its exit code through the development session.

If you already have a successful Debug build, `sharpite dev --no-build` starts that build with the development server and watcher. Your latest C# changes only take effect after a successful rebuild.

## Set a build-time icon

Set `SharpiteIcon` in the project inside a `PropertyGroup`.

```xml
<PropertyGroup>
  <SharpiteIcon>assets/app.ico</SharpiteIcon>
</PropertyGroup>
```

An explicit SDK `ApplicationIcon` or `Win32Resource` takes precedence. Without a custom icon, Sharpite uses its green S logo. Rebuild the app to update its executable icon.
