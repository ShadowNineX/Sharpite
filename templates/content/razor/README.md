# StarterProject

Run `dotnet run` and click the counter. Change `FrontendDirectoryName/App.razor` to edit the component. Register its services in `BackendDirectoryName/Program.cs`. Saving Razor or C# restarts the app. CSS edits reload the page.

Publish this starter with `dotnet publish -c Release`. To try the [Native AOT preview](https://shadowninex.github.io/Sharpite/publishing/#interactive-razor-preview), use `dotnet publish -c Release -r win-x64 -p:PublishAot=true` on Windows or substitute `linux-x64` on Linux.

To use `sharpite dev` directly, install the optional CLI with `dotnet tool install --global Sharpite.Cli`. Run `sharpite --version` to [check your setup](https://shadowninex.github.io/Sharpite/tooling/#command-not-found).

Windows Release builds use a native GUI window. The System backend publishes a single executable by default. Keep the `chromium/` directory alongside the app when using bundled Chromium.
