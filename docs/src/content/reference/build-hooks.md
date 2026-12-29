---
title: Customize builds and development
---

# Customize builds and development

Use MSBuild targets in your app project or a `Directory.Build.targets` file to prepare resources before Sharpite generates bindings and packages frontend assets. This recipe opts into a profile explicitly and writes a small frontend asset before `SharpiteBindings`:

```xml
<Project>
  <Target Name="PrepareAppAssets" BeforeTargets="SharpiteBindings"
          Condition="'$(DesignTimeBuild)' != 'true' and '$(SharpiteBindingsOnly)' != 'true' and ('$(MY_APP_HOOK_PROFILE)' == 'dev' or '$(MY_APP_HOOK_PROFILE)' == 'build')">
    <PropertyGroup>
      <_AppRuntime Condition="'$(RuntimeIdentifier)' != ''">$(RuntimeIdentifier)</_AppRuntime>
      <_AppRuntime Condition="'$(_AppRuntime)' == ''">$(NETCoreSdkRuntimeIdentifier)</_AppRuntime>
    </PropertyGroup>
    <MakeDir Directories="$(MSBuildProjectDirectory)/$(SharpiteFrontendDirectory)" />
    <WriteLinesToFile File="$(MSBuildProjectDirectory)/$(SharpiteFrontendDirectory)/build-info.txt"
                      Lines="profile=$(MY_APP_HOOK_PROFILE);configuration=$(Configuration);runtime=$(_AppRuntime)"
                      Overwrite="true" WriteOnlyWhenDifferent="true" />
    <!-- Replace this example with your own finite preparation command. -->
    <Exec Command="dotnet --version" />
  </Target>
</Project>
```

The target runs before `SharpiteBindings`, which is a dependency of `SharpiteGenerate`; the latter invokes frontend asset packaging. A failed `Exec` stops the build by default. Keep commands finite, quote paths, and do not interpolate untrusted values into shell commands. Configure a separate working directory or tool path when your command needs one. `DesignTimeBuild` excludes IDE design-time evaluation, and `SharpiteBindingsOnly` excludes the CLI's bindings-only command.

Choose a profile in the parent environment so it is available to the initial build and watched rebuilds. For example, in PowerShell:

```powershell
$env:MY_APP_HOOK_PROFILE = 'dev'
dotnet run --project ./MyApp.csproj -r win-x64
```

Use `build` with `dotnet build` or `dotnet publish`, selecting the target RID with `-r`, to run the same target under a release-oriented profile. The example uses `RuntimeIdentifier` when supplied and the SDK host RID otherwise. Match your own commands and assets to the chosen runtime; cross-publishing does not make an executable for the target platform runnable on the build host.

`sharpite dev` delegates to `dotnet run`. The initial Debug build runs before the development session starts, including before its Vite server starts. When C#, Razor or project files change, the session rebuilds with the same configuration, target framework and RID, and sets `SharpiteDevBuild=true`. Environment variables are inherited by that rebuild. Arbitrary MSBuild properties passed only on the initial command line are **not** forwarded to watched rebuilds: put persistent choices in the project or parent environment. A Vite server that is already running remains running during a watched rebuild, so a hook must not start a second long-running server. `SharpiteDevBuild` identifies those rebuilds and bindings-only CLI calls; it does not identify the initial development build.

There is no distinct built-in before-development-session command that runs only for `sharpite dev`. A Debug-conditioned target also runs for ordinary Debug builds. Use an explicit profile as above when that distinction matters. `dotnet run --no-build` skips the initial build and therefore its hook. The installed-package smoke `eng/test-installed-build-hooks.ps1` exercises the target, a failing command and a real watched restart; platform-specific commands and Vite integrations still need their own tests.

## Watch shared build inputs

Add `SharpiteDevWatchDirectory` items to restart a supervised Debug session when inputs in another directory change. This is useful for linked sources, shared templates and build input files in a sibling project.

```xml
<ItemGroup>
  <SharpiteDevWatchDirectory Include="../Shared Inputs" />
</ItemGroup>
```

Use existing directories with absolute paths or paths relative to the project. Each watch includes subdirectories. Sharpite ignores `bin`, `obj`, `node_modules`, `dist`, `.git` and `artifacts` below the project and watched directories, even if an item points into one of those directories within the project. Use the physical path when an ancestor is a directory link, such as `/private/tmp` for paths under `/tmp` on macOS. Changes trigger the same binding refresh, build and restart used for normal source edits. Declare your build inputs separately through MSBuild items such as `Compile` or `EmbeddedResource`. The watcher covers supervised `sharpite dev` and `dotnet run` desktop sessions in Debug.
