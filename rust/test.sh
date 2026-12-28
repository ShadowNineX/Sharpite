#!/bin/sh
# Run GUI checks on the actual process main thread, outside Rust's test threads.
set -eu
directory=$(CDPATH= cd -- "$(dirname -- "$0")" && pwd)
export CARGO_TARGET_DIR="${CARGO_TARGET_DIR:-$directory/../artifacts/rust-native}"
manifest="$directory/Cargo.toml"
build_probe() {
    cargo build --manifest-path "$manifest" --release --locked --features native-probes --bin native-probe
}
case ${1:-} in
  unit) cargo test --manifest-path "$manifest" --release --locked --lib ;;
  desktop)
    build_probe
    case $(uname -s) in
      Linux) timeout -k 5s 30s "$CARGO_TARGET_DIR/release/native-probe" ;;
      Darwin) "$CARGO_TARGET_DIR/release/native-probe" ;;
    esac ;;
  macos-*)
    if [ "$(uname -s)" != Darwin ]; then
      echo "$1 requires macOS." >&2
      exit 1
    fi
    build_probe
    "$CARGO_TARGET_DIR/release/native-probe" "$1" ;;
  *) echo 'Expected unit, desktop or a named macOS probe.' >&2; exit 1 ;;
esac
