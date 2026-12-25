#!/bin/sh
set -eu
published=${1:?usage: sh eng/test-appimage.sh PUBLISHED_DIRECTORY RUNTIME CLI_COMMAND [CLI_ARGUMENTS...]}
runtime=${2:?Pass a verified AppImage type 2 runtime.}
shift 2
test "$#" -gt 0

repo=$(CDPATH= cd -- "$(dirname -- "$0")/.." && pwd)
fixture=$(mktemp -d "${TMPDIR:-/tmp}/sharpite-appimage-test.XXXXXX")
image="$fixture/Sharpite Demo.AppImage"
"$@" icons "$repo/src/Sharpite.Build/sharpite.png" --output "$fixture/generated" --name sharpite-demo
sed 's|../../../../src/Sharpite.Build/sharpite.png|generated/hicolor|' "$repo/samples/Sharpite.Demo/packaging/linux/appimage.json" > "$fixture/appimage.json"
manifest="$fixture/appimage.json"
"$@" bundle appimage --input "$published" --manifest "$manifest" --runtime "$runtime" --output "$image"
test -x "$image"

if "$@" bundle appimage --input "$published" --manifest "$manifest" --runtime "$runtime" --output "$image" > "$fixture/overwrite.log" 2>&1; then
    echo 'The bundler overwrote an existing AppImage.' >&2
    exit 1
fi
grep -q 'Package already exists' "$fixture/overwrite.log"
(cd "$fixture" && "$image" --appimage-extract > "$fixture/extract.log")
appdir="$fixture/squashfs-root"
test -x "$appdir/AppRun"
cmp "$published/Sharpite.Demo" "$appdir/usr/lib/sharpite-demo/Sharpite.Demo"
cmp "$published/libsharpite_native.so" "$appdir/usr/lib/sharpite-demo/libsharpite_native.so"
test -f "$appdir/usr/lib/libwebkit2gtk-4.1.so.0"
test -x "$appdir/usr/libexec/webkit/WebKitWebProcess"
test -x "$appdir/usr/libexec/webkit/WebKitNetworkProcess"
test -f "$appdir/.DirIcon"
cmp "$fixture/generated/hicolor/256x256/apps/sharpite-demo.png" "$appdir/.DirIcon"
for size in 16 24 32 48 64 128 256 512 1024; do
    cmp "$fixture/generated/hicolor/${size}x${size}/apps/sharpite-demo.png" "$appdir/usr/share/icons/hicolor/${size}x${size}/apps/sharpite-demo.png"
done
grep -Fx 'Exec=sharpite-demo %U' "$appdir/sharpite-demo.desktop"
grep -Fx 'MimeType=application/vnd.sharpite.demo;x-scheme-handler/sharpite-demo;' "$appdir/sharpite-demo.desktop"
grep -F '<glob pattern="*.spdoc"' "$appdir/usr/share/mime/packages/sharpite-demo.xml"

document="$fixture/Open with spaces #1.spdoc"
printf 'A Sharpite document\n' > "$document"
mkdir -p "$fixture/data" "$fixture/cache" "$fixture/config"
export XDG_DATA_HOME="$fixture/data" XDG_CACHE_HOME="$fixture/cache" XDG_CONFIG_HOME="$fixture/config"
export DOTNET_BUNDLE_EXTRACT_BASE_DIR="$fixture/dotnet"
if ! (cd "$fixture" && APPIMAGE_EXTRACT_AND_RUN=1 LD_DEBUG=libs timeout -k 5s 90s "$image" --smoke --no-tray \
        --test-file-activation "$document") > "$fixture/run.log" 2>&1; then
    grep -Ei 'error|failed|not found|bwrap|WebKitWebProcess|PASS:' "$fixture/run.log" | tail -60 >&2
    exit 1
fi
grep '^PASS: ' "$fixture/run.log"
grep -m 1 'calling init: .*/usr/lib/libwebkit2gtk-4.1.so.0' "$fixture/run.log"
grep -m 1 'initialize program: .*WebKitWebProcess' "$fixture/run.log"
grep -m 1 'initialize program: .*WebKitNetworkProcess' "$fixture/run.log"
echo "PASS: byte-preserving AppImage packaging, bundled WebKit and document launch at $fixture"
