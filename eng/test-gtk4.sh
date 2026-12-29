#!/bin/sh
# Run with the caller's X11 or Wayland display. No Sharpite runtime is replaced.
set -eu
root=$(CDPATH= cd -- "$(dirname -- "$0")/.." && pwd)
pkg-config --print-errors --exists gtk4 webkitgtk-6.0 javascriptcoregtk-6.0 gio-2.0 gobject-2.0 glib-2.0
mkdir -p "$root/artifacts"
out=$(mktemp -d "$root/artifacts/gtk4-probe.XXXXXXXX")
target_dir=${CARGO_TARGET_DIR:-"$root/artifacts/rust-native"}
host=$(rustc -vV | sed -n 's/^host: //p')
cargo build --manifest-path "$root/rust/gtk4/Cargo.toml" --locked --release --target "$host" --target-dir "$target_dir"
cp "$target_dir/$host/release/sharpite-gtk4-probe" "$out/probe"
cc -std=c11 -Wall -Wextra -Werror "$root/rust/gtk4/lifecycle_probe.c" -pthread -ldl -o "$out/lifecycle-probe"
library="$target_dir/$host/release/libsharpite_gtk4_lifecycle.so"

# Ubuntu restricts new user namespaces. Give only these disposable test
# executables permission to start WebKit's own sandbox.
restriction=/proc/sys/kernel/apparmor_restrict_unprivileged_userns
if [ "${GITHUB_ACTIONS:-}" = true ] && [ "${RUNNER_ENVIRONMENT:-}" = github-hosted ] &&
    [ -r "$restriction" ] && [ "$(cat "$restriction")" = 1 ]; then
    case "$out" in
        /home/runner/work/*) ;;
        *) echo "Unexpected GitHub runner workspace: $out" >&2; exit 1 ;;
    esac
    case "$out" in
        *[!a-zA-Z0-9._/-]*) echo 'Unsupported characters in the probe path.' >&2; exit 1 ;;
    esac
    policy=$(mktemp "$RUNNER_TEMP/sharpite-gtk4.XXXXXXXX")
    printf 'abi <abi/4.0>,\ninclude <tunables/global>\n"%s/probe" flags=(unconfined) {\n  userns,\n}\n"%s/lifecycle-probe" flags=(unconfined) {\n  userns,\n}\n' "$out" "$out" >"$policy"
    sudo apparmor_parser -a "$policy"
    trap 'sudo apparmor_parser -R "$policy"' EXIT
fi

timeout -k 5s 45s "$out/probe"
timeout -k 5s 45s "$out/lifecycle-probe" "$library"

(
    SHARPITE_GTK4_TEST_PROFILE_ROOT=$(mktemp -d "$out/profile.XXXXXXXX")
    XDG_DATA_HOME="$SHARPITE_GTK4_TEST_PROFILE_ROOT/data"
    XDG_CACHE_HOME="$SHARPITE_GTK4_TEST_PROFILE_ROOT/cache"
    export SHARPITE_GTK4_TEST_PROFILE_ROOT XDG_DATA_HOME XDG_CACHE_HOME
    mkdir -m 700 "$XDG_DATA_HOME" "$XDG_CACHE_HOME"
    timeout -k 5s 45s "$out/lifecycle-probe" "$library" --profile-write
    timeout -k 5s 45s "$out/lifecycle-probe" "$library" --profile-read
)
