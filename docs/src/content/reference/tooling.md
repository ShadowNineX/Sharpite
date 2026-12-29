# Development tools

[Create an app](../getting-started/development.md) and run `dotnet run` from the folder containing its `.csproj`.

| Command | What you need |
| --- | --- |
| `dotnet new sharpite` | Install the project templates with `dotnet new install Sharpite.Templates`. |
| `bun sharpite dev` or `bun run dev` | Run `bun install` in a Vite-based starter's `frontend/` folder. |
| `sharpite dev` | [Install the global command](#use-the-global-command) to run it from any project subfolder. |
| `sharpite tool checkport` | [Check a development endpoint](#check-a-development-port) with one TCP connection. |
| `sharpite inspect wix-upgrade-code` | [Read a Windows MSI family code](#inspect-an-msi-upgrade-code) on any desktop host. |
| `sharpite completions <shell>` | Generate command completions for your shell. |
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

### Run a self-contained 32-bit Windows command

From a Sharpite source checkout, publish the command for x86 and run it from your project directory.

```powershell
dotnet publish src/Sharpite.Cli -c Release -r win-x86 --self-contained true -p:UseAppHost=true -o artifacts/cli-win-x86
./artifacts/cli-win-x86/Sharpite.Cli.exe --help
```

The .NET 11.0.101 tool installer does not create x86 shims. Use the published executable path for commands such as `completions powershell` when you need the CLI itself to run under WOW64.

## Check a development port

Use `sharpite tool checkport` in a build hook or shell script to see whether a development service accepts TCP connections.

```sh
sharpite tool checkport --port 5173
sharpite tool checkport --url http://127.0.0.1:5173/
```

`--host` defaults to `localhost`. A URL supplies its own host and port, with defaults of 80 for HTTP and 443 for HTTPS. The command checks TCP reachability within a one-second deadline, including IPv4 or IPv6 fallback when a host resolves to both. Exit status `0` means the port accepted the connection, `1` means the check failed, and `2` means the endpoint or arguments were invalid. A successful connection produces no output. [Wails 3.2.0 checkport](https://github.com/wailsapp/wails/blob/v3.2.0/v3/internal/commands/tool_checkport.go)

## Inspect an MSI upgrade code

Read the exact `upgradeCode` configured in your [Windows packaging manifest](publishing.md#package-for-windows-with-nsis-or-msi).

```sh
sharpite inspect wix-upgrade-code --manifest windows.json
```

When migrating a Tauri app, use the product name from the release you shipped to calculate its default code. If that Tauri release configured `bundle.windows.wix.upgradeCode`, use the configured override to identify its package family.

```sh
sharpite inspect wix-upgrade-code --tauri-product-name 'My App'
```

Both forms print one GUID. This read-only command works without WiX, published files, or an installed MSI. Sharpite packaging still requires an explicit `upgradeCode` in the manifest. [Tauri CLI 2.13.1 derivation](https://github.com/tauri-apps/tauri/blob/tauri-cli-v2.13.1/crates/tauri-cli/src/inspect.rs)

## Enable shell completions

Completion follows the installed command's option and argument definitions. For example, after typing `sharpite icons "source image.png" --o`, press Tab to complete `--output`. The `--` separator ends option suggestions.

Run `sharpite completions <shell>` with the global command installed. Use `bash`, `elvish`, `fish`, `powershell` or `zsh`. `--shell` and `-s` also accept the shell name. The command writes a script to standard output. Save or load that script using your shell's completion setup.

In Bash, load the script for the current session.

```bash
sharpite completions bash > sharpite.bash
source ./sharpite.bash
```

In PowerShell, dot-source the generated script.

```powershell
sharpite completions powershell > sharpite-completions.ps1
. ./sharpite-completions.ps1
```

The scripts use the installed CLI to suggest commands, subcommands, options and shell names. Arguments following `--` are passed to the app and are outside the CLI's suggestions.

## Parse desktop application arguments

Add [System.CommandLine](https://www.nuget.org/packages/System.CommandLine/3.0.0) to your app project with `dotnet add package System.CommandLine --version 3.0.0`. Parse the app's arguments before building the desktop host so help, version output and invalid input can exit without opening a window. With single-instance mode, use the same parser for `Activated` tokens. [System.CommandLine parsing and invocation](https://learn.microsoft.com/en-us/dotnet/standard/commandline/model-binding) · [Sharpite activation](../desktop/activation.md).

In the HTML starter, replace `backend/Program.cs` with this example. The root command and `preview` subcommand both accept `--zoom` (`-z`) and `--compact` (`-c`). The short command name `show` is an alias for `preview`.

```csharp
using Sharpite;
using System.CommandLine;
using System.Globalization;

var (initial, exitCode) = ParseLaunch(args);
if (initial is null) return exitCode;
LaunchPage.Apply(initial);

using var app = SharpiteApp.CreateBuilder(args)
    .Identity("org.example.launch-settings", "Launch Settings")
    .UseSingleInstance()
    .MainWindow(window => window.Title("Launch Settings"))
    .Build();
app.Activated += tokens =>
{
    var (next, _) = ParseLaunch(tokens, showDiagnostics: false);
    if (next is not null) LaunchPage.Apply(next);
};
app.Run();
return Environment.ExitCode;

static (LaunchOptions? Options, int ExitCode) ParseLaunch(string[] tokens, bool showDiagnostics = true)
{
    var zoom = new Option<int>("--zoom", "-z")
    {
        Description = "Zoom percentage from 50 to 200.", DefaultValueFactory = _ => 100, Recursive = true,
        CustomParser = result =>
        {
            if (result.Tokens.Count != 1 || !int.TryParse(result.Tokens[0].Value, CultureInfo.InvariantCulture, out var value))
            {
                result.AddError("Use a whole number for zoom.");
                return 0;
            }
            if (value is < 50 or > 200) result.AddError("Use a zoom from 50 to 200.");
            return value;
        }
    };
    var compact = new Option<bool>("--compact", "-c") { Description = "Open in compact mode.", Recursive = true };
    var preview = new Command("preview", "Open in preview mode.");
    preview.Aliases.Add("show");
    var command = new RootCommand("Launch Settings") { zoom, compact, preview };
    LaunchOptions? options = null;
    command.SetAction(result => { options = new(result.GetValue(zoom), result.GetValue(compact), false); });
    preview.SetAction(result => { options = new(result.GetValue(zoom), result.GetValue(compact), true); });
    var parsed = command.Parse(tokens, new ParserConfiguration { ResponseFileTokenReplacer = null });
    var exitCode = parsed.Invoke(new InvocationConfiguration
    {
        Output = showDiagnostics ? Console.Out : TextWriter.Null,
        Error = showDiagnostics ? Console.Error : TextWriter.Null
    });
    return (options, exitCode);
}

/// <summary>App-selected settings that can be read by the packaged page.</summary>
/// <param name="ZoomPercent">The initial zoom percentage.</param>
/// <param name="Compact">Whether compact mode is enabled.</param>
/// <param name="Preview">Whether the preview subcommand was selected.</param>
public sealed record LaunchOptions(int ZoomPercent, bool Compact, bool Preview);

/// <summary>Shares the latest accepted launch settings with the packaged page.</summary>
public static class LaunchPage
{
    private static LaunchOptions current = new(100, false, false);
    internal static void Apply(LaunchOptions options) => Volatile.Write(ref current, options);

    /// <summary>Returns the settings from the most recent accepted app launch.</summary>
    [JsFunction]
    public static LaunchOptions GetLaunchOptions() => Volatile.Read(ref current);
}
```

Run `dotnet run -- preview -z 125 -c` to open the app with those settings. Run `dotnet run -- preview --help` for subcommand usage and `dotnet run -- --zoom 300` to see the validation error. An already-running instance receives valid launch tokens through `Activated` and updates the settings returned by the binding. The parser disables response-file expansion and suppresses command output during activation.

Replace the starter's `frontend/index.html` with the page below. It loads the new binding directly, so the starter's `frontend/main.js` greeting module is no longer loaded.

```html
<!doctype html>
<meta charset="utf-8">
<title>Launch Settings</title>
<button type="button">Refresh settings</button>
<output></output>
<script type="module">
  import { getLaunchOptions } from '/sharpite/bindings.js';

  async function render() {
    const options = await getLaunchOptions();
    document.querySelector('output').textContent = JSON.stringify(options);
  }

  document.querySelector('button').addEventListener('click', render);
  await render();
</script>
```

Each call returns the latest accepted settings. The page receives the fields in `LaunchOptions`, and this recipe leaves the `DesktopAccess.Activation` grant disabled. If you publish a Windows GUI executable with `OutputType` set to `WinExe`, provide an app-specific path for diagnostics or a console companion if users need help and error text in their terminal.

Run `pwsh ./eng/test-desktop-app-arguments.ps1` from a Sharpite checkout to build this recipe and check its help, version, and validation paths. Add `-Desktop` inside a graphical session to exercise the generated binding and single-instance forwarding. Use `-Chromium` to select the staged Chromium runtime, or `-PublishAot` to test a Native AOT publish with the target platform's toolchain.

This recipe covers typed defaults, aliases, boolean flags, validation, help, version and subcommands using app-owned C# definitions. For a JSON-defined command tree and a permission-scoped match map, use the [declarative app CLI recipe](cli-matches.md). [Tauri CLI plugin](https://v2.tauri.app/plugin/cli/) · [Tauri CLI 2.5.0](https://v2.tauri.app/release/cli/v2.5.0/).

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

## Test generated bindings without a window

Use the `@sharpite/vite/testing` entry point from your frontend tests. The mock installs one in-memory host in the current JavaScript environment. It refuses to replace an existing bridge. Keep it out of your application entry point.

For a Vite starter, run `bun sharpite bindings -o ./test/generated` in `frontend/`. Create `frontend/test/client.test.mjs` and run `node --test test/client.test.mjs` from `frontend/`. Regenerate the client after editing your backend.

```js
import assert from 'node:assert/strict';
import test from 'node:test';
import { mockSharpite } from '@sharpite/vite/testing';
import { greet, desktop } from './generated/bindings.js';

test('greets a visitor and updates the preview', async () => {
  const host = mockSharpite({
    invoke({ name, args }) {
      if (name === 'greet') return 'Hello, ' + args[0];
      if (name === 'desktop:windows.list') return ['main', 'preview'];
      if (name === 'desktop:fs.assetUrl' && args[0] === 'photos' && args[1] === 'cat.png')
        return 'sharpite-asset://localhost/' + 'a'.repeat(32);
      throw new Error('forbidden');
    },
  });
  try {
    assert.equal(await greet('Ada'), 'Hello, Ada');
    assert.deepEqual(await desktop.windows.list(), ['main', 'preview']);
    assert.match(await desktop.fs.assetUrl('photos', 'cat.png'), /^sharpite-asset:/);
    await assert.rejects(desktop.fs.assetUrl('private', 'cat.png'), /forbidden/);
    const themes = [];
    const off = desktop.theme.onChanged(theme => themes.push(theme));
    host.emit('desktop:theme.changed', 'dark');
    off();
    assert.deepEqual(themes, ['dark']);
  } finally {
    host.dispose();
  }
});
```

Look up operation names in the exported client. The handler supplies the window list, permissions, file URLs and results. A fixture URL grants no file access. Test real grants, schemes and native behavior in a running app too.

Use `stream(call)` alongside `invoke(call)` to return an iterable or async iterable. A call includes its positional `args`, an optional `binaryIndex` and an abort `signal`. Check the signal in long-running handlers. Throw `bindingError(name, code, message, details)` from the testing entry point for a declared backend error. Use `await host.request(name, value)` to exercise a handler registered by the page.

Dispose the host after each test to remove listeners, cancel outstanding calls and detach the mock. Run tests sharing one global environment sequentially.

To exercise native windows and service calls together, [run a desktop app test](automation.md).

## Recover from a failed build

- **SHARPITE002** reports a binding generator failure. For a duplicate export, follow the two source locations and rename or exclude one method. A rejected contract keeps the last successful editor declarations. Save a correction to retry in watch mode.
- **SHARPITE003** reports frontend packaging failure. Check the preceding Vite or asset message and run `sharpite doctor --project <path>`. For a Vite app, install dependencies from the app directory with `bun install --cwd frontend`.
- **SHARPITE010** means the Chromium runtime is unavailable for your target. Check the [supported platforms and package reference](../desktop/chromium.md#add-chromium-to-an-existing-app), then run `dotnet restore`.
- **C# compiler errors** retain their code and source location. During a Debug rebuild, correct the error and save a watched file to restart the app. A restart loses in-memory state. If the initial build failed before the watcher started, rerun the original command.

Stop the watcher with Ctrl+C. A normal app exit propagates its exit code through the development session.

If you already have a successful Debug build, `sharpite dev --no-build` starts that build with the development server and watcher. Your latest C# changes only take effect after a successful rebuild.

## Set a build-time icon

Use [the icons command](icons.md) to create an ICO file from a square PNG. Set `SharpiteIcon` in the project inside a `PropertyGroup`.

```xml
<PropertyGroup>
  <SharpiteIcon>assets/app.ico</SharpiteIcon>
</PropertyGroup>
```

An explicit SDK `ApplicationIcon` or `Win32Resource` takes precedence. Without a custom icon, Sharpite uses its green S logo. Rebuild the app to update its executable icon.
