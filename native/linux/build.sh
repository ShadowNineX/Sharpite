#!/bin/sh
set -eu
out=${1:?usage: build.sh OUTPUT_DIRECTORY}
mkdir -p "$out"
cc -std=c11 -O2 -fPIC -shared -fvisibility=hidden "$(dirname "$0")/sharpite.c" -o "$out/libsharpite_native.so" $(pkg-config --cflags --libs gtk+-3.0 webkit2gtk-4.1) -ldl
