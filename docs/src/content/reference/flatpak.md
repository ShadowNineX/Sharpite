# Package a Linux app as a Flatpak

This workflow stages a self-contained `linux-x64` or `linux-arm64` Sharpite publish as a local Flatpak manifest. It uses `org.gnome.Platform` and `org.gnome.Sdk` branch 51, which the [Tauri Flatpak guide](https://v2.tauri.app/distribute/flatpak/) uses for WebKitGTK applications. The manifest contains only local sources. The runtime and SDK must already be installed for the target architecture before an offline build.

The stager requires PowerShell 7.3 or later. Building and running the result requires Linux, Flatpak, flatpak-builder, the GNOME 51 runtime and SDK, and a compatible graphical session. Build the publish against a Linux baseline compatible with the runtime. A self-contained .NET publish still depends on system libraries. The system WebView backend is the intended target. This workflow has not yet been verified with the optional Chromium backend.

## Prepare the app

Publish the app for the intended architecture, keeping the complete output folder together. Run the publish command from the app project.

```sh
dotnet publish -c Release -r linux-x64 --self-contained true -o ./publish-linux-x64
```

For ARM64 use `linux-arm64` and `aarch64` in the staging and build commands below. The stager checks the ELF architecture of the root executable. It cannot prove the whole publish is self-contained or that every native library is compatible. Build separately for each architecture.

Choose a unique reverse-DNS app ID with at least three components. This stager accepts ASCII letters, digits and underscores in each component, starting with a letter. Prepare a square 128, 256 or 512 pixel PNG, a desktop entry, and an AppStream MetaInfo file. Set the desktop entry's `Exec` and `Icon` to the app ID, not the executable filename. This example uses `notes.desktop`.

```ini
[Desktop Entry]
Type=Application
Name=Notes
Exec=org.example.Notes
Icon=org.example.Notes
Terminal=false
Categories=Utility;
```

The MetaInfo must have a matching component ID and desktop launchable. Include the other metadata needed for your distribution, including real license and release information. This example shows the required IDs.

```xml
<component type="desktop-application">
  <id>org.example.Notes</id>
  <name>Notes</name>
  <summary>Write and organize notes</summary>
  <metadata_license>CC0-1.0</metadata_license>
  <project_license>MIT</project_license>
  <launchable type="desktop-id">org.example.Notes.desktop</launchable>
  <description><p>Write notes on your desktop.</p></description>
</component>
```

Replace the example IDs, descriptions and licenses with your own. Validate the finished metadata with `desktop-file-validate` and `appstreamcli validate` on your Linux packaging host. The stager checks the fields needed to connect the app, launcher and icon, plus basic PNG structure and dimensions. It does not replace those validators or fully decode the icon.

## Stage, build and test

Run the stager from the Sharpite repository with your paths and executable name.

```sh
pwsh -NoProfile -File ./eng/flatpak/stage.ps1 \
  -Publish /path/to/publish-linux-x64 -Id org.example.Notes -Entry Notes \
  -Arch x86_64 -Desktop /path/to/notes.desktop \
  -Metainfo /path/to/notes.metainfo.xml -Icon /path/to/notes.png \
  -Output ./artifacts/flatpak-notes
```

The output path must not exist or overlap the publish directory. The publish must not contain symbolic links. The script copies the publish and metadata, creates a launcher, and generates `org.example.Notes.json`. Invalid input fails before staging. If an I/O failure interrupts copying, inspect the incomplete output and choose a fresh output directory for another attempt.

With the GNOME 51 SDK and runtime already installed, build without fetching sources or changing an installed application.

```sh
cd artifacts/flatpak-notes
flatpak-builder --disable-download --arch=x86_64 --state-dir=./state --repo=./repo \
  ./build org.example.Notes.json
flatpak build-bundle ./repo ./Notes.flatpak org.example.Notes
```

You can run a local sandbox smoke test from a graphical session.

```sh
flatpak-builder --run --arch=x86_64 --state-dir=./state \
  ./build org.example.Notes.json org.example.Notes
```

Check startup, navigation, dialogs and shutdown. The builder's `--run` sandbox differs from an installed application for filesystem permissions. Test the actual bundle in a disposable user installation before distributing it. The build directory and local repository can be retained for diagnosis. The stager's own offline fixture checks run with `pwsh -NoProfile -File ./eng/flatpak/test-stage.ps1`. They check metadata and manifest generation. A Linux launch needs a separate test.

The default manifest grants Wayland, fallback X11, graphics and shared memory access. It does not grant network, home-directory, host filesystem or unrestricted D-Bus access. Use desktop portals where possible. Add and review only the permissions your app actually needs. Tray icons, network features, host commands, file access and desktop integrations can require additional permissions or portal support. See [Flatpak sandbox permissions](https://docs.flatpak.org/en/latest/sandbox-permissions.html).

## Let users select documents through the portal

Use the ordinary [file picker APIs](../desktop/desktop-api.md#file-pickers) from a bundled app. Inside Flatpak, the GTK native chooser uses the desktop FileChooser portal when it is available. The picker can return a document-portal path under the runtime directory. Open the returned path or use the existing scoped picker APIs to grant the page access. The sandbox can keep direct access to the rest of the host filesystem disabled. [GTK native chooser](https://docs.gtk.org/gtk3/class.FileChooserNative.html) · [XDG FileChooser portal](https://flatpak.github.io/xdg-desktop-portal/docs/doc-org.freedesktop.portal.FileChooser.html).

For disposable GitHub-hosted CI, `eng/flatpak/verify-ci.sh` can install the GNOME runtime and SDK into an isolated user data directory, build a bundle and run the installed demo smoke test. It requires a graphical session, D-Bus, working Flatpak sandbox support and sufficient disk space for the runtimes and build artifacts. It does not install system packages or change the system Flatpak installation.

A local binary-based manifest and `.flatpak` bundle do not establish Flathub eligibility. Flathub has separate [submission requirements](https://docs.flathub.org/docs/for-app-authors/requirements), including metadata, permissions, source and current runtime requirements. Verify those requirements and the latest supported runtime when preparing a submission.
