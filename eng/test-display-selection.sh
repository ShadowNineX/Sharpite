#!/usr/bin/env bash
# Requires independent X11 and Wayland displays. Reuse exactly the same published app.
set -euo pipefail
: "${DISPLAY:?X11 display required}" "${WAYLAND_DISPLAY:?Wayland display required}"
unset GDK_BACKEND WAYLAND_SOCKET
export SHARPITE_TRACE=1
mkdir -p artifacts/wayland
check() {
  local scenario=$1 expected=$2
  shift 2
  local engine log
  for engine in system chromium; do
    local args=(--smoke --no-tray --two-windows)
    if [[ $engine == chromium ]]; then args+=(--chromium); fi
    log="artifacts/wayland/$scenario-$engine.log"
    if ! timeout -k 5s 90s env "$@" artifacts/chromium-tests/Sharpite.Demo/Sharpite.Demo "${args[@]}" >"$log" 2>&1 ||
       ! grep -qx "Sharpite GTK display: $expected" "$log" || ! grep -q '^PASS:' "$log"; then
      head -12 "$log" >&2
      tail -15 "$log" >&2
      return 1
    fi
    echo "PASS: $scenario ($engine) selected $expected"
  done
}

check wayland-session GdkWaylandDisplay XDG_SESSION_TYPE=wayland
check x11-session GdkX11Display XDG_SESSION_TYPE=x11
check missing-wayland GdkX11Display XDG_SESSION_TYPE=wayland WAYLAND_DISPLAY=sharpite-missing
check missing-x11 GdkWaylandDisplay -u DISPLAY XDG_SESSION_TYPE=x11
check override GdkX11Display XDG_SESSION_TYPE=wayland GDK_BACKEND=x11
