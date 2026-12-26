# Package a Linux app with Snapcraft

Generate a Snapcraft project from a fresh, **non-single-file, self-contained** Linux publish. The generator supports `linux-x64` and `linux-arm64` apphosts and verifies that the Sharpite adapter and .NET runtime libraries have the same ELF architecture. Run it on Linux so Unix file permissions for any additional sidecars are preserved. Publish on a system compatible with the target `core24` base.

```sh
dotnet publish MyApp.csproj -c Release -r linux-x64 --self-contained true -p:PublishSingleFile=false -o ./publish-linux-x64
pwsh ./eng/snapcraft/New-SnapcraftProject.ps1 \
  -Publish ./publish-linux-x64 -Executable MyApp -Name myapp \
  -Version 1.0.0 -Title 'My App' -Icon ./assets/icon.png
```

The command prints a new directory under `artifacts/snapcraft-*`. It copies the complete publish, including hidden files, into `payload/app` and creates a desktop entry and icon. The input publish must contain `<Executable>.runtimeconfig.json`, `libhostfxr.so`, `libhostpolicy.so`, `libcoreclr.so`, and `libsharpite_native.so`. A filename-only apphost, simple Snap name and title, valid version, and PNG with a complete header and end marker are required. Symlinks and junctions in the publish are rejected. The generator does not mutate the publish or overwrite an earlier project.

For ARM64 publish with `-r linux-arm64` and stage the corresponding publish directory. Each generated project targets **one** architecture. Build it on the matching architecture with Snapcraft, snapd and a configured build provider already available.

```sh
cd artifacts/snapcraft-myapp-...
snapcraft pack
```

The project uses `core24`, strict confinement and the GNOME extension. The extension supplies GTK desktop integration and the WebKitGTK 4.1 helper layout. Do not add a competing layout. Runtime packages for the self-contained .NET host are staged separately. Snapcraft may download the base, GNOME platform and build dependencies. Additional native libraries and sidecars used by your app must be packaged and tested for the target system.

The GNOME extension supplies desktop, desktop-legacy, OpenGL, Wayland, X11 and, on core24, GSettings interfaces and its content plugs. Additional interfaces are **opt-in**. For example, append `-Plug network,home` only if the app needs outbound network access and non-hidden home files. Other accepted interfaces are `network-bind`, `audio-playback`, `audio-record`, `camera`, and `removable-media`. Their availability and automatic connection depend on snapd and store policy. A declared plug does not guarantee access. Review the [interface documentation](https://snapcraft.io/docs/supported-interfaces) for each capability. Neither the generator nor the verification script publishes a snap.

Test staging without Snapcraft with `pwsh ./eng/snapcraft/Test-SnapcraftProject.ps1`. It checks both ELF architectures, copied bytes, desktop metadata and rejected input using disposable files under `artifacts/snapcraft-*`. A built package is not implied by this staging test.

For a real build and installed launch test, use a **disposable Linux desktop VM** with a working graphical session, snapd, Snapcraft and noninteractive `sudo`. Create a dedicated app probe that writes a unique readiness marker to standard output only after its webview has rendered. The following script builds the generated project, refuses to replace an already installed snap, installs the resulting local snap with `--dangerous`, launches it, and checks that marker. It leaves the snap installed in the VM.

```sh
sh ./eng/snapcraft/verify-disposable.sh --install-in-disposable-vm \
  ./artifacts/snapcraft-myapp-... myapp 'WEBVIEW READY'
```

Run the build and launch check separately on x64 and ARM64, including a clean desktop environment and any interfaces your app needs. WebKit's process sandbox can interact with Snap confinement and the host's namespace policy. The generated project does not disable it. Verify the webview really renders on each target. The helper does not test store publication, upgrades, deep links, file associations or every desktop. Test those separately before distribution. See [Snapcraft GNOME extension](https://ubuntu.com/docs/snapcraft/9/reference/extensions/gnome-extension/), [platforms](https://snapcraft.io/docs/architectures/) and [Tauri's Snapcraft guide](https://v2.tauri.app/distribute/snapcraft/).
