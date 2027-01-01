# Private GTK4 qualification

The GTK4 probe library is separate from the desktop runtime package. Build it
with the GTK4 and WebKitGTK 6 development libraries and the repository's Rust
toolchain.

## Window decorations

The private adapter accepts borderless windows at startup and lets each window
toggle and query GTK decorations. The lifecycle probe checks the native GTK
property before the first show, while mapped, and across hide and show. It also
checks a decorated peer and rejects operations after close.

## Fullscreen

The private adapter submits ordinary fullscreen requests before first show or
while mapped. Window inspection reports the state acknowledged by the window
manager. Set `SHARPITE_GTK4_TEST_WINDOW_CONTROLS=1` when running the lifecycle
probe with Openbox or Weston to verify both startup and live entry and exit.
[GTK fullscreen documentation](https://docs.gtk.org/gtk4/method.Window.fullscreen.html).

## Message dialogs

The private adapter supports owned GTK message dialogs with the OK, OK/Cancel,
Yes/No, and Yes/No/Cancel button sets. Custom captions keep the same response
roles and preserve literal text. The lifecycle probe verifies these results
alongside the legacy alert, dialog dismissal, owner closure, and shutdown.
Run `bash eng/test-gtk4.sh` inside an isolated X11 or Wayland session.

## File choosers

The private adapter supports opening one or more existing files or folders and
selecting a save destination. The save chooser confirms overwrite in GTK and
returns the chosen path to the host without writing the file.
Run `SHARPITE_GTK4_TEST_FILE_CHOOSERS=1 GDK_DEBUG=no-portals bash eng/test-gtk4.sh`
inside a disposable X11 or Wayland session to exercise GTK's native fallback.
The [hosted job](../../.github/workflows/qualify-gtk4.yml) configures those sessions.
GTK file dialogs require GTK 4.10 or later.

## Named WebKit sessions

`bash eng/test-gtk4.sh` creates disposable XDG data and cache roots and runs
separate writer and reader processes. The fixture checks that views with the
same key share a session, distinct keys stay isolated, and each named profile
reopens its own persistent cookie store. Its synthetic cookie domain is never
requested over the network.

## Clipboard

Run from the repository root on Linux with Python 3, D-Bus, Xvfb, Openbox,
`xprop`, Weston, GTK3, libX11 and libXtst available. The launcher checks its
prerequisites and gives each selected mode its own session.

```sh
host=$(rustc -vV | sed -n 's/^host: //p')
build="$PWD/artifacts/rust-native"
cargo build --locked --release --manifest-path rust/gtk4/Cargo.toml \
  --target "$host" --target-dir "$build"
bash rust/gtk4/clipboard-fixture.sh "$build/$host/release/libsharpite_gtk4_lifecycle.so"
```

An optional second argument selects `x11`, `wayland` or `seatless`. The default
runs all three. X11 uses Openbox on a fresh authenticated Xvfb. The seated
Wayland probe runs Weston on its own Xvfb to obtain genuine seat serials.
The seatless probe uses headless Weston. The fixture verifies the Xvfb process
and cookie before sending input, and removes its private session on exit.

The cross-process checks cover Unicode transfer in both directions, HTML with
a plain-text fallback, empty strings, clear, and a timed-out clipboard read.
The image checks compare exact RGBA pixels in both directions over PNG and
exercise absent, malformed, oversized, and stalled transfers.
Sensitive writes report unavailable and preserve the previous selection because
the GTK4 clipboard API cannot reliably provide KDE's sensitive marker.

## Media permissions

The mock-media fixture uses WebKit's synthetic camera and microphone inside
private X11 and Wayland sessions. Bubblewrap supplies a fresh device namespace,
private application data and an isolated network namespace. Install the
clipboard section's display tools, Bubblewrap and GStreamer's base and good
plugin sets, then build the probe library as above.

```sh
cc -std=c11 -Wall -Wextra -Werror rust/gtk4/lifecycle_probe.c -pthread -ldl -o "$build/lifecycle-probe"
bash rust/gtk4/mock-media-fixture.sh "$build/lifecycle-probe" "$build/$host/release/libsharpite_gtk4_lifecycle.so"
```

An optional third argument selects `x11` or `wayland`. Exit status 2 reports
that a prerequisite or an isolated session is unavailable. The hosted
workflow scopes Ubuntu's user namespace permission to its disposable fixture
executables when the runner requires it.
