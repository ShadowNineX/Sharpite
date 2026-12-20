#!/bin/sh
set -eu
root=$(CDPATH= cd -- "$(dirname -- "$0")/.." && pwd)
mkdir -p "$root/artifacts"
output=$(mktemp -d "$root/artifacts/linux-x11-hotkeys.XXXXXX")
sh "$root/native/linux/build.sh" "$output" >"$output/build.log" 2>&1 || { cat "$output/build.log"; exit 1; }
cc -std=c11 -O2 "$root/native/linux/tests/x11_hotkeys.c" -o "$output/test" \
  -L"$output" -Wl,-rpath,'$ORIGIN' -lsharpite_native $(pkg-config --cflags --libs gdk-x11-3.0 x11 xtst)

Xvfb -displayfd 3 -screen 0 640x480x24 -nolisten tcp 3>"$output/display" >"$output/xvfb.log" 2>&1 &
server=$!
trap 'kill "$server" 2>/dev/null || true; wait "$server" 2>/dev/null || true' EXIT
for attempt in $(seq 1 50); do
  if [ -s "$output/display" ]; then break; fi
  if ! kill -0 "$server" 2>/dev/null; then tail -20 "$output/xvfb.log"; exit 1; fi
  sleep 0.1
done
number=$(cat "$output/display")
case "$number" in ''|*[!0-9]*) tail -20 "$output/xvfb.log"; exit 1 ;; esac
export DISPLAY=":$number"
export SHARPITE_HOTKEY_TEST_DISPLAY="$DISPLAY"
export GDK_BACKEND=x11
export XDG_CONFIG_HOME="$output/config" XDG_DATA_HOME="$output/data" XDG_CACHE_HOME="$output/cache"
export XDG_STATE_HOME="$output/state" GSETTINGS_BACKEND=memory NO_AT_BRIDGE=1
unset WAYLAND_DISPLAY
XDG_SESSION_TYPE=x11 timeout 15s "$output/test" system
XDG_SESSION_TYPE=x11 timeout 15s "$output/test" chromium-container
XDG_SESSION_TYPE=wayland timeout 15s "$output/test" wayland-session
