#!/usr/bin/env bash
# Run after eng/test-chromium.ps1, or use --system-only after eng/build.ps1 -PublishTests.
# Use --existing-display for a live Wayland session with both backends.
set -euo pipefail
unset DISPLAY WAYLAND_SOCKET GDK_BACKEND
export XDG_SESSION_TYPE=wayland LIBGL_ALWAYS_SOFTWARE=1 WEBKIT_DISABLE_DMABUF_RENDERER=1
export SHARPITE_TRACE=1
out=artifacts/wayland
mkdir -p "$out"

if [[ ${1:-} != --existing-display ]]; then
  XDG_RUNTIME_DIR=$(mktemp -d)
  export XDG_RUNTIME_DIR WAYLAND_DISPLAY=sharpite-ci
  printf '%s\n' '[core]' 'backend=headless' 'renderer=pixman' 'xwayland=false' >"$XDG_RUNTIME_DIR/weston.ini"
  weston --config="$XDG_RUNTIME_DIR/weston.ini" --socket="$WAYLAND_DISPLAY" --idle-time=0 \
    --width=1440 --height=960 --log="$out/weston.log" &
  compositor=$!
  trap 'kill "$compositor" 2>/dev/null || true; wait "$compositor" || true' EXIT
  for i in {1..100}; do
    [[ -S "$XDG_RUNTIME_DIR/$WAYLAND_DISPLAY" ]] && break
    kill -0 "$compositor" 2>/dev/null || break
    sleep 0.1
  done
  if [[ ! -S "$XDG_RUNTIME_DIR/$WAYLAND_DISPLAY" ]]; then
    cat "$out/weston.log" >&2
    exit 1
  fi
  # Use a distinct session bus so the test watcher cannot replace the desktop's tray service.
  SHARPITE_TEST_PRIVATE_DISPLAY=1 CARGO_TARGET_DIR="${CARGO_TARGET_DIR:-$PWD/artifacts/rust-native}" \
    dbus-run-session -- cargo test --manifest-path rust/Cargo.toml --release --locked --lib \
      wayland_status_notifier_tracks_hosts_and_dispatches_current_menu -- --ignored --nocapture --test-threads=1
  SHARPITE_TEST_PRIVATE_DISPLAY=1 CARGO_TARGET_DIR="${CARGO_TARGET_DIR:-$PWD/artifacts/rust-native}" \
    dbus-run-session -- cargo test --manifest-path rust/Cargo.toml --release --locked --lib \
      window_input_enabled_preserves_child_and_peer_state -- --ignored --nocapture --test-threads=1
  SHARPITE_TEST_PRIVATE_DISPLAY=1 GDK_BACKEND=wayland CARGO_TARGET_DIR="${CARGO_TARGET_DIR:-$PWD/artifacts/rust-native}" \
    dbus-run-session -- timeout -k 5s 45s cargo test --manifest-path rust/Cargo.toml --release --locked --lib \
      gtk3_window_shape_updates_bounding_region_and_preserves_input_policy -- --ignored --nocapture --test-threads=1
  SHARPITE_TEST_PRIVATE_DISPLAY=1 CARGO_TARGET_DIR="${CARGO_TARGET_DIR:-$PWD/artifacts/rust-native}" \
    dbus-run-session -- cargo test --manifest-path rust/Cargo.toml --release --locked --lib \
      cursor_position_and_owned_window_movement -- --ignored --nocapture --test-threads=1
  SHARPITE_TEST_PRIVATE_DISPLAY=1 GDK_BACKEND=wayland CARGO_TARGET_DIR="${CARGO_TARGET_DIR:-$PWD/artifacts/rust-native}" \
    dbus-run-session -- timeout -k 5s 45s cargo test --manifest-path rust/Cargo.toml --release --locked --lib \
      linux::window::renderer_recovery_fixture::webkit_renderer_loss_allows_a_replacement_view \
      -- --ignored --exact --nocapture --test-threads=1
  SHARPITE_TEST_PRIVATE_DISPLAY=1 GDK_BACKEND=wayland CARGO_TARGET_DIR="${CARGO_TARGET_DIR:-$PWD/artifacts/rust-native}" \
    dbus-run-session -- timeout -k 5s 45s cargo test --manifest-path rust/Cargo.toml --release --locked --lib \
      linux::window::window_menu_fixture::gtk3_window_menu_visibility_preserves_layout_and_shortcuts \
      -- --ignored --exact --nocapture --test-threads=1
  SHARPITE_TEST_PRIVATE_DISPLAY=1 GDK_BACKEND=wayland \
    dbus-run-session -- timeout -k 5s 120s dotnet run --project tests/Fixtures/LinuxRendererRecoveryProbe -c Release
  SHARPITE_TEST_PRIVATE_DISPLAY=1 GDK_BACKEND=wayland \
    dbus-run-session -- pwsh -NoProfile -File ./eng/test-linux-move-events.ps1 -DisplayBackend Wayland
  SHARPITE_TEST_PRIVATE_DISPLAY=1 GDK_BACKEND=wayland CARGO_TARGET_DIR="${CARGO_TARGET_DIR:-$PWD/artifacts/rust-native}" \
    dbus-run-session -- cargo test --manifest-path rust/Cargo.toml --release --locked --lib \
      linux::clipboard::tests::seatless_wayland_clipboard_reports_unavailable_without_aborting \
      -- --ignored --exact --nocapture --test-threads=1
  SHARPITE_TEST_PRIVATE_DISPLAY=1 GDK_BACKEND=wayland CARGO_TARGET_DIR="${CARGO_TARGET_DIR:-$PWD/artifacts/rust-native}" \
    dbus-run-session -- timeout -k 5s 45s cargo test --manifest-path rust/Cargo.toml --release --locked --lib \
      named_file_filters_preserve_gtk_selection_and_legacy_patterns -- --ignored --nocapture --test-threads=1
  SHARPITE_TEST_PRIVATE_DISPLAY=1 CARGO_TARGET_DIR="${CARGO_TARGET_DIR:-$PWD/artifacts/rust-native}" \
    SHARPITE_TEST_INITIAL_ICON="$PWD/src/Sharpite.Build/sharpite.png" \
    SHARPITE_TEST_REPLACEMENT_ICON="$PWD/docs/public/favicon.png" \
    dbus-run-session -- cargo test --manifest-path rust/Cargo.toml --release --locked --lib \
      linux::app_icon::tests::app_icon_updates_existing_and_future_windows_and_restores_startup \
      -- --ignored --exact --nocapture --test-threads=1
fi

sh rust/test.sh desktop

smoke() {
  local name=$1 backend=$2 app=$3
  shift 3
  local log="$out/$name-$backend.log"
  if [[ $backend == chromium ]]; then set -- "$@" --chromium; fi
  echo "Wayland $name ($backend)"
  if ! timeout -k 5s 90s "$app" --smoke "$@" >"$log" 2>&1 ||
     ! grep -q '^PASS:' "$log" || ! grep -qx 'Sharpite GTK display: GdkWaylandDisplay' "$log"; then
    tail -50 "$log" >&2
    return 1
  fi
  grep '^PASS:' "$log"
  if [[ $backend == chromium ]]; then
    if ! grep -Eq '^Sharpite Chromium [0-9]+ Paint [1-9]' "$log" ||
       ! grep -q '^Sharpite Chromium shutdown .*cleanup acknowledged: True, exit code: 0$' "$log"; then
      tail -50 "$log" >&2
      return 1
    fi
  fi
}

resource_schemes() {
  local backend=$1
  local log="$out/resource-schemes-$backend.log"
  local args=()
  if [[ $backend == chromium ]]; then args+=(-Chromium); fi
  if ! pwsh -NoProfile -File ./eng/test-resource-schemes.ps1 "${args[@]}" >"$log" 2>&1 ||
     ! grep -Fxq 'PASS: named resource origins, browser requests, scheme page and cancellation' "$log" ||
     ! grep -Fxq 'Sharpite GTK display: GdkWaylandDisplay' "$log"; then
    tail -50 "$log" >&2
    return 1
  fi
  grep '^PASS:' "$log"
}

if [[ ${1:-} == --system-only ]]; then
  smoke managed system samples/Sharpite.Demo/bin/Debug/net11.0/Sharpite.Demo --no-tray --two-windows --test-size-constraints
  smoke aot system artifacts/demo-aot/Sharpite.Demo --no-tray --two-windows --borderless --test-size-constraints
  smoke interop system samples/Sharpite.RazorInteropDemo/bin/Debug/net11.0/Sharpite.RazorInteropDemo
  resource_schemes system
  pwsh -NoProfile -File ./eng/test-cursor-position.ps1 -ExpectUnavailable
  pwsh -NoProfile -File ./eng/test-desktop-paths.ps1
  pwsh -NoProfile -File ./eng/test-desktop-images.ps1
  pwsh -NoProfile -File ./eng/test-document-title.ps1
  pwsh -NoProfile -File ./eng/test-fullscreen-monitor.ps1 -Simple
  exit 0
fi

SHARPITE_TEST_BROWSER="$PWD/artifacts/chromium-tests/Sharpite.Demo/chromium/sharpite_browser" \
  dotnet test --project tests/Wayland/Sharpite.Wayland.Tests.csproj
apps=artifacts/chromium-tests
for backend in system chromium; do
  smoke managed "$backend" "$apps/Sharpite.Demo/Sharpite.Demo" --no-tray --two-windows --test-size-constraints
  smoke aot "$backend" "$apps/demo-aot/Sharpite.Demo" --no-tray --two-windows --borderless --test-size-constraints
  smoke interop "$backend" "$apps/Sharpite.RazorInteropDemo/Sharpite.RazorInteropDemo"
  resource_schemes "$backend"
  if [[ $backend == chromium ]]; then
    pwsh -NoProfile -File ./eng/test-document-title.ps1 -Chromium
  else
    pwsh -NoProfile -File ./eng/test-document-title.ps1
  fi
done

pwsh -NoProfile -File ./eng/test-desktop-paths.ps1
pwsh -NoProfile -File ./eng/test-desktop-images.ps1

# Only after the Wayland-only runs finish, provide an independent X display.
if [[ ${1:-} != --existing-display ]]; then
  xvfb-run -a -s "-screen 0 1280x1024x24 -noreset" bash eng/test-display-selection.sh
fi
