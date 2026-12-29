# Private GTK4 managed fixture

Run this Linux fixture inside a private X11 or Wayland session with its own
D-Bus session and XDG directories. It needs the repository's .NET and Bun web
build prerequisites, the GTK4 and WebKitGTK 6 development packages, and the same
native build tools as `eng/test-gtk4.sh`.

From the repository root, build the private library and the fixture:

```sh
host=$(rustc -vV | sed -n 's/^host: //p')
build="$PWD/artifacts/gtk4-managed-fixture"
cargo build --locked --release --manifest-path rust/gtk4/Cargo.toml \
  --target "$host" --target-dir "$build/native" --features managed-fixture
dotnet build rust/gtk4/managed_fixture/ManagedFixture.csproj -c Release -o "$build/app"
timeout -k 5s 45s dotnet "$build/app/ManagedFixture.dll" \
  "$build/native/$host/release/libsharpite_gtk4_lifecycle.so"
```

The fixture uses the normal Sharpite app builder, generated bindings and
embedded HTML assets. Its private native resolver selects the explicit GTK4
library for this process. The fixture ABI imports cover startup with default
asset handling. The project includes Sharpite's standard startup icon and
defines no tray or menu.

Set `SHARPITE_GTK4_OWNER_PROBE=1` to exercise a nonmodal window created with
`OwnedBy`. The test vetoes the first owner close, then verifies that accepting
the owner's close detaches the companion before its own cancellable close.

Set `SHARPITE_GTK4_ICON_PROBE=x11` in X11 to verify the stock icon, runtime
changes and the oversized PNG fallback through `xprop` and the real
`_NET_WM_ICON` property. The fixture uses `/usr/bin/xprop` by default. To use
a private extraction, set `SHARPITE_GTK4_XPROP` to its absolute executable path.

On native Wayland, runtime bitmap updates require GTK 4.20 or newer and a
compositor advertising `xdg_toplevel_icon_manager_v1`. Set
`SHARPITE_GTK4_ICON_PROBE=wayland-no-toplevel-icon` in a compositor without that
protocol to verify that the managed runtime icon setters report unavailable.
With the protocol, use `SHARPITE_GTK4_ICON_PROBE=wayland-toplevel-icon` and
`WAYLAND_DEBUG=client` to verify startup, changes and square buffer dimensions
for a rectangular PNG.
The embedded icon can still load at startup. Where the compositor uses desktop
entries for launcher icons, it chooses that icon using the Wayland application
ID and the matching installed desktop entry. The fixture sets its own GLib
program name before GTK initialization so the test can observe that identity in
`WAYLAND_DEBUG=client`.
