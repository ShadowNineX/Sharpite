#!/bin/sh
set -eu
root=$(CDPATH= cd -- "$(dirname -- "$0")/.." && pwd)
build=${SHARPITE_CEF_BUILD:-"$root/artifacts/cef/build-linux-x64"}
output="$root/artifacts/chromium/linux-x64"

cmake -S "$root/native/chromium" -B "$build" -G Ninja -DCMAKE_BUILD_TYPE=Release
cmake --build "$build" --parallel "${CMAKE_BUILD_PARALLEL_LEVEL:-8}"
cmake --install "$build" --prefix "$output"
