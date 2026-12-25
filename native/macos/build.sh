#!/bin/sh
set -eu
out=${1:?usage: build.sh OUTPUT_DIRECTORY}
mkdir -p "$out"
clang -fobjc-arc -dynamiclib -fvisibility=hidden "$(dirname "$0")/sharpite.m" -framework Carbon -framework Cocoa -framework CoreGraphics -framework ImageIO -framework WebKit -framework UserNotifications -framework UniformTypeIdentifiers -framework LocalAuthentication -o "$out/libsharpite_native.dylib"
