#!/bin/sh
# Build the system adapter only. App projects consume the prebuilt cdylib.
set -eu
out=${1:?usage: build.sh OUTPUT_DIRECTORY [RUST_TARGET]}
directory=$(CDPATH= cd -- "$(dirname -- "$0")" && pwd)
export CARGO_TARGET_DIR="${CARGO_TARGET_DIR:-$directory/../../artifacts/rust-native}"
manifest="$directory/Cargo.toml"
case $(uname -s) in
  Darwin) suffix=dylib ;;
  Linux) suffix=so ;;
  *) echo 'Expected a Linux or macOS build host.' >&2; exit 1 ;;
esac
if [ -n "${2:-}" ]; then
  cargo build --manifest-path "$manifest" --release --locked --lib --target "$2"
  result="$CARGO_TARGET_DIR/$2/release"
else
  cargo build --manifest-path "$manifest" --release --locked --lib
  result="$CARGO_TARGET_DIR/release"
fi
mkdir -p "$out"
cp "$result/libsharpite_native.$suffix" "$out/"
