#!/bin/sh
# Stage a test binary with its fixture name as argv[0].
set -eu
directory=$(CDPATH= cd -- "$(dirname -- "$0")" && pwd)
export CARGO_TARGET_DIR="${CARGO_TARGET_DIR:-$directory/../artifacts/rust-native}"
cargo build --manifest-path "$directory/Cargo.toml" --locked --release --features linux-fixtures --bin linux-fixture
cp "$CARGO_TARGET_DIR/release/linux-fixture" "${1:?expected destination path}"
