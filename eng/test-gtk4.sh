#!/bin/sh
# Run with the caller's X11 or Wayland display. No Sharpite runtime is replaced.
set -eu
root=$(CDPATH= cd -- "$(dirname -- "$0")/.." && pwd)
pkg-config --print-errors --exists gtk4 webkitgtk-6.0 javascriptcoregtk-6.0 gio-2.0 gobject-2.0 glib-2.0
mkdir -p "$root/artifacts"
out=$(mktemp -d "$root/artifacts/gtk4-probe.XXXXXXXX")
rustc --edition 2021 -D warnings "$root/rust/gtk4/probe.rs" -o "$out/probe"
timeout -k 5s 45s "$out/probe"
