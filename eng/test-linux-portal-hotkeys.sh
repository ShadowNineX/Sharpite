#!/bin/sh
set -eu
root=$(CDPATH= cd -- "$(dirname -- "$0")/.." && pwd)
mode_list='legacy registry'
bridge=
if [ "$#" -gt 1 ]; then
  echo 'usage: test-linux-portal-hotkeys.sh [WEBKIT_PROBE_APPHOST]' >&2
  exit 2
fi
if [ "$#" -eq 1 ]; then
  bridge=$(realpath "$1")
  test -x "$bridge"
  mode_list="$mode_list bridge"
fi
mkdir -p "$root/artifacts"
output=$(mktemp -d "$root/artifacts/linux-portal-hotkeys.XXXXXX")
tests="$root/native/linux/tests"
sh "$root/native/linux/build.sh" "$output" >"$output/build.log" 2>&1 || { cat "$output/build.log"; exit 1; }
cc -std=c11 -O2 -Wall -Wextra -Werror "$tests/portal_hotkeys_service.c" -o "$output/portal" \
  $(pkg-config --cflags --libs gio-2.0)
cc -std=c11 -O2 -Wall -Wextra -Werror "$tests/portal_hotkeys.c" -o "$output/test" \
  -L"$output" -Wl,-rpath,'$ORIGIN' -lsharpite_native $(pkg-config --cflags --libs gio-2.0)

for mode in $mode_list; do (
  fixture="$output/$mode"
  mkdir -p "$fixture/config" "$fixture/data/applications" "$fixture/cache" "$fixture/state"
  runtime=$(mktemp -d)
  trap 'rmdir "$runtime" 2>/dev/null || true' EXIT
  export XDG_CONFIG_HOME="$fixture/config" XDG_DATA_HOME="$fixture/data" XDG_CACHE_HOME="$fixture/cache"
  export XDG_STATE_HOME="$fixture/state" XDG_RUNTIME_DIR="$runtime"
  export GSETTINGS_BACKEND=memory NO_AT_BRIDGE=1 XDG_SESSION_TYPE=wayland GDK_BACKEND=x11
  export LIBGL_ALWAYS_SOFTWARE=1 WEBKIT_DISABLE_DMABUF_RENDERER=1
  unset WAYLAND_DISPLAY DISPLAY XAUTHORITY DBUS_SESSION_BUS_ADDRESS AT_SPI_BUS_ADDRESS
  dbus-run-session -- sh -eu -c '
    output=$1
    mode=$2
    app=$3
    fixture="$output/$mode"
    export SHARPITE_PORTAL_TEST_BUS="$DBUS_SESSION_BUS_ADDRESS" SHARPITE_PORTAL_TEST_APP=com.sharpite.PortalProbe
    cat > "$XDG_DATA_HOME/applications/$SHARPITE_PORTAL_TEST_APP.desktop" <<EOF
[Desktop Entry]
Type=Application
Name=Sharpite Test Portal
Exec=$output/test
NoDisplay=true
EOF

    Xvfb -displayfd 3 -screen 0 640x480x24 -nolisten tcp 3>"$fixture/display" >"$fixture/xvfb.log" 2>&1 &
    display_server=$!
    registry=$mode
    if [ "$mode" = bridge ]; then registry=registry; fi
    "$output/portal" "$registry" >"$fixture/portal.log" 2>&1 &
    service=$!
    trap "kill $service $display_server 2>/dev/null || true; wait $service $display_server 2>/dev/null || true" EXIT
    for attempt in $(seq 1 50); do
      if [ -s "$fixture/display" ]; then break; fi
      if ! kill -0 "$display_server" 2>/dev/null; then cat "$fixture/xvfb.log"; exit 1; fi
      sleep 0.1
    done
    number=$(cat "$fixture/display")
    case "$number" in ""|*[!0-9]*) cat "$fixture/xvfb.log"; exit 1 ;; esac
    export DISPLAY=":$number" SHARPITE_PORTAL_TEST_DISPLAY=":$number"
    if ! gdbus wait --session --timeout 5 org.freedesktop.portal.Desktop; then cat "$fixture/portal.log"; exit 1; fi
    if [ "$mode" = bridge ]; then
      mkdir "$fixture/app"
      cp -R "$(dirname "$app")/." "$fixture/app/"
      cp "$output/libsharpite_native.so" "$fixture/app/"
      if ! timeout 40s "$fixture/app/$(basename "$app")"; then cat "$fixture/portal.log"; exit 1; fi
    elif ! timeout 24s "$output/test" "$mode"; then cat "$fixture/portal.log"; exit 1; fi
  ' sharpite-portal-test "$output" "$mode" "$bridge"
); done
