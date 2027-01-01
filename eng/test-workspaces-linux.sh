#!/bin/sh
# The probe needs an EWMH window manager and leaves the caller's desktop alone.
set -eu
root=$(CDPATH= cd -- "$(dirname -- "$0")/.." && pwd)
mkdir -p "$root/artifacts"
scratch=$(mktemp -d "$root/artifacts/workspaces-linux.XXXXXXXX")
export CARGO_TARGET_DIR="${CARGO_TARGET_DIR:-$root/artifacts/rust-native}"
export GDK_BACKEND=x11 SHARPITE_TEST_X11_WORKSPACES=1 SHARPITE_TEST_PRIVATE_DISPLAY=1
export XDG_CONFIG_HOME="$scratch/config" XDG_DATA_HOME="$scratch/data" XDG_CACHE_HOME="$scratch/cache"
mkdir -p "$XDG_CONFIG_HOME" "$XDG_DATA_HOME" "$XDG_CACHE_HOME"
dbus-run-session -- xvfb-run -a -s '-screen 0 1280x1024x24 -noreset -nolisten tcp' \
    sh -ec '
        export SHARPITE_HOTKEY_TEST_DISPLAY="$DISPLAY"
        openbox --sm-disable >"$1/openbox.log" 2>&1 &
        wm=$!
        trap '\''kill "$wm" 2>/dev/null || true'\'' EXIT
        cargo test --manifest-path "$2/rust/Cargo.toml" --locked --release --lib \
          linux::window::workspace_tests::workspace_hint_tracks_openbox_desktop -- --ignored --exact --nocapture
        SHARPITE_TEST_EXPECT_KEEP_BELOW=1 cargo test --manifest-path "$2/rust/Cargo.toml" --locked --release --lib \
          window_keep_below_checks_live_wm_and_preserves_opposite_mode -- --ignored --nocapture --test-threads=1
        timeout -k 5s 45s cargo test --manifest-path "$2/rust/Cargo.toml" --locked --release --lib \
          message_dialog_severity_uses_native_style_owner_and_buttons -- --ignored --nocapture --test-threads=1
        timeout -k 5s 45s cargo test --manifest-path "$2/rust/Cargo.toml" --locked --release --lib \
          linux::window::window_menu_fixture::gtk3_window_menu_visibility_preserves_layout_and_shortcuts \
          -- --ignored --exact --nocapture --test-threads=1
        timeout -k 5s 45s cargo test --manifest-path "$2/rust/Cargo.toml" --locked --release --lib \
          linux::window::renderer_recovery_fixture::webkit_renderer_loss_allows_a_replacement_view \
          -- --ignored --exact --nocapture --test-threads=1
        timeout -k 5s 120s dotnet run --project "$2/tests/Fixtures/LinuxRendererRecoveryProbe" -c Release
        timeout -k 5s 45s cargo test --manifest-path "$2/rust/Cargo.toml" --locked --release --lib \
          linux::services::native_file_picker_fixture:: -- --ignored --nocapture --test-threads=1
        timeout -k 5s 45s cargo test --manifest-path "$2/rust/Cargo.toml" --locked --release --lib \
          window_input_enabled_preserves_child_and_peer_state -- --ignored --nocapture --test-threads=1
        timeout -k 5s 45s cargo test --manifest-path "$2/rust/Cargo.toml" --locked --release --lib \
          gtk3_window_shape_updates_bounding_region_and_preserves_input_policy -- --ignored --nocapture --test-threads=1
        timeout -k 5s 45s cargo test --manifest-path "$2/rust/Cargo.toml" --locked --release --lib \
          cursor_position_and_owned_window_movement -- --ignored --nocapture --test-threads=1
        timeout -k 5s 45s cargo test --manifest-path "$2/rust/Cargo.toml" --locked --release --features linux-fixtures --lib \
          gtk_file_drag_phases -- --ignored --nocapture --test-threads=1
        timeout -k 5s 45s cargo test --manifest-path "$2/rust/Cargo.toml" --locked --release --features linux-fixtures --lib \
          gtk_x11_resize_drag_tracks_genuine_owned_press_and_direction -- --ignored --nocapture --test-threads=1
        timeout -k 5s 45s cargo test --manifest-path "$2/rust/Cargo.toml" --locked --release --features linux-fixtures --lib \
          cursor_appearance_restores_defaults_and_previous_device_overrides -- --ignored --nocapture --test-threads=1
        timeout -k 5s 45s cargo test --manifest-path "$2/rust/Cargo.toml" --locked --release --features linux-fixtures --lib \
          gtk3_transient_hide_preserves_window_and_owned_modal -- --ignored --nocapture --test-threads=1
        SHARPITE_TEST_INITIAL_ICON="$2/src/Sharpite.Build/sharpite.png" \
          SHARPITE_TEST_REPLACEMENT_ICON="$2/docs/public/favicon.png" \
          timeout -k 5s 45s cargo test --manifest-path "$2/rust/Cargo.toml" --locked --release --lib \
          linux::app_icon::tests::app_icon_updates_existing_and_future_windows_and_restores_startup \
          -- --ignored --exact --nocapture --test-threads=1
        pwsh -NoProfile -File "$2/eng/test-workspaces.ps1" -ExpectBottomPlacement
        pwsh -NoProfile -File "$2/eng/test-fullscreen-monitor.ps1" -Simple
        pwsh -NoProfile -File "$2/eng/test-linux-move-events.ps1" -DisplayBackend X11
    ' sh "$scratch" "$root"
