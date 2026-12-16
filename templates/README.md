# Sharpite templates

Install the local package with `dotnet new install ./Sharpite.Templates.0.1.0.nupkg` and make the adjacent Sharpite packages available to NuGet. Create a plain HTML app with `dotnet new sharpite -n MyApp`. Use `--frontend vite` or `--frontend razor` to select a different frontend.

In the new directory, run `dotnet run`. For Vite, run `bun install --cwd frontend` first. The plugin ships in `frontend/vendor/`. Keep the archive in source control.
