#!/bin/sh
set -eu
published=${1:?usage: sh eng/test-appimage.sh PUBLISHED_DIRECTORY RUNTIME CLI_COMMAND [CLI_ARGUMENTS...]}
runtime=${2:?Pass a verified AppImage type 2 runtime.}
shift 2
test "$#" -gt 0

repo=$(CDPATH= cd -- "$(dirname -- "$0")/.." && pwd)
fixture=$(mktemp -d "${TMPDIR:-/tmp}/sharpite-appimage-test.XXXXXX")
image="$fixture/Sharpite Demo.AppImage"
input="$fixture/publish input"
mkdir "$input"
cp -a "$published/." "$input/"
printf 'A bundled resource\n' > "$input/help.txt"
"$@" icons "$repo/src/Sharpite.Build/sharpite.png" --output "$fixture/generated" --name sharpite-demo
mkdir -p "$fixture/extra inputs/tree/sharpite-extras"
printf 'An extra AppImage file\n' > "$fixture/extra inputs/Read me.txt"
printf '#!/bin/sh\nexit 0\n' > "$fixture/extra inputs/tree/sharpite-extras/helper"
chmod 700 "$fixture/extra inputs/tree/sharpite-extras/helper"
write_manifest() {
    sample="$repo/samples/Sharpite.Demo/packaging/linux/appimage.json"
    sed -e 's|../../../../src/Sharpite.Build/sharpite.png|generated/hicolor|' -e '$d' "$sample"
    printf '  ,"files": %s\n}\n' "$1"
}
manifest="$fixture/appimage.json"
write_manifest '{"/usr/share/sharpite-extras/Read me.txt":"extra inputs/Read me.txt","usr/share":"extra inputs/tree"}' > "$manifest"
"$@" bundle appimage --input "$input" --manifest "$manifest" --runtime "$runtime" --output "$image"
test -x "$image"

if "$@" bundle appimage --input "$input" --manifest "$manifest" --runtime "$runtime" --output "$image" > "$fixture/overwrite.log" 2>&1; then
    echo 'The bundler overwrote an existing AppImage.' >&2
    exit 1
fi
grep -q 'Package already exists' "$fixture/overwrite.log"
(cd "$fixture" && "$image" --appimage-extract > "$fixture/extract.log")
appdir="$fixture/squashfs-root"
test -x "$appdir/AppRun"
cmp "$published/Sharpite.Demo" "$appdir/usr/lib/sharpite-demo/Sharpite.Demo"
cmp "$published/libsharpite_native.so" "$appdir/usr/lib/sharpite-demo/libsharpite_native.so"
cmp "$input/help.txt" "$appdir/usr/lib/sharpite-demo/help.txt"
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
cmp "$fixture/extra inputs/Read me.txt" "$appdir/usr/share/sharpite-extras/Read me.txt"
cmp "$fixture/extra inputs/tree/sharpite-extras/helper" "$appdir/usr/share/sharpite-extras/helper"
test "$(stat -c %a "$appdir/usr/share/sharpite-extras/helper")" = 744

expect_files_rejection() {
    name=$1
    files=$2
    diagnostic=$3
    shift 3
    rejected="$fixture/$name.AppImage"
    write_manifest "$files" > "$fixture/rejected.json"
    if timeout -k 5s 90s "$@" bundle appimage --input "$input" --manifest "$fixture/rejected.json" \
        --runtime "$runtime" --output "$rejected" > "$fixture/$name.log" 2>&1; then
        echo "Expected AppImage files rejection for $name." >&2
        exit 1
    fi
    grep -Fq "$diagnostic" "$fixture/$name.log" || { cat "$fixture/$name.log" >&2; exit 1; }
    test ! -e "$rejected"
}

mkdir "$fixture/extra inputs/unsafe tree" "$fixture/overlap"
ln -s '../Read me.txt' "$fixture/extra inputs/unsafe tree/symlink"
ln -s 'tree' "$fixture/extra inputs/linked directory"
mkfifo "$fixture/extra inputs/fifo"
expect_files_rejection traversal '{"../escape":"extra inputs/Read me.txt"}' 'Use an AppDir path' "$@"
expect_files_rejection collision '{"/AppRun":"extra inputs/Read me.txt"}' 'conflicts with an existing entry' "$@"
expect_files_rejection destination-link '{"/usr/bin/sharpite-demo/child":"extra inputs/Read me.txt"}' 'conflicts with an existing entry' "$@"
expect_files_rejection source-link '{"/usr/share/unsafe":"extra inputs/unsafe tree"}' 'without links' "$@"
expect_files_rejection parent-link '{"/usr/share/unsafe":"extra inputs/linked directory/sharpite-extras/helper"}' 'without links' "$@"
expect_files_rejection fifo '{"/usr/share/unsafe":"extra inputs/fifo"}' 'Expected a regular AppImage files source' "$@"
expect_files_rejection source-overlap '{"/usr/share/unsafe":"."}' 'Write the package outside the input directory' \
    env TMPDIR="$fixture/overlap" "$@"
echo "PASS: AppImage custom paths, exact bytes and modes, and unsafe path rejection at $fixture"
if [ "${SHARPITE_APPIMAGE_BUILD_ONLY:-0}" = 1 ]; then exit 0; fi

document="$fixture/Open with spaces #1.spdoc"
printf 'A Sharpite document\n' > "$document"
mkdir -p "$fixture/data" "$fixture/cache" "$fixture/config"
export XDG_DATA_HOME="$fixture/data" XDG_CACHE_HOME="$fixture/cache" XDG_CONFIG_HOME="$fixture/config"
export DOTNET_BUNDLE_EXTRACT_BASE_DIR="$fixture/dotnet"
if ! (cd "$fixture" && APPIMAGE_EXTRACT_AND_RUN=1 LD_DEBUG=libs timeout -k 5s 90s "$image" --smoke --no-tray \
        --test-packaged-activation 'sharpite-demo://open/package' --test-file-activation "$document") > "$fixture/run.log" 2>&1; then
    grep -Ei 'error|failed|not found|bwrap|WebKitWebProcess|PASS:' "$fixture/run.log" | tail -60 >&2
    exit 1
fi
grep -Fx 'OK: packaged app resource directory and resolution' "$fixture/run.log"
grep '^PASS: ' "$fixture/run.log"
grep -m 1 'calling init: .*/usr/lib/libwebkit2gtk-4.1.so.0' "$fixture/run.log"
grep -m 1 'initialize program: .*WebKitWebProcess' "$fixture/run.log"
grep -m 1 'initialize program: .*WebKitNetworkProcess' "$fixture/run.log"
echo "PASS: byte-preserving AppImage packaging, bundled WebKit and document launch at $fixture"

# Optional: exercise an older GStreamer pkg-config file without pluginscannerdir.
# Requires host GStreamer development metadata, plugins and scanner; no downloads.
if [ "${SHARPITE_APPIMAGE_TEST_MEDIA:-0}" = 1 ]; then
    SHARPITE_REAL_PKG_CONFIG=$(command -v pkg-config)
    export SHARPITE_REAL_PKG_CONFIG
    mkdir "$fixture/pkg-shim" "$fixture/media-extract"
    cat > "$fixture/pkg-shim/pkg-config" <<'EOF'
#!/bin/sh
if [ "$1" = '--variable=pluginscannerdir' ] && [ "$2" = 'gstreamer-1.0' ]; then exit 0; fi
exec "$SHARPITE_REAL_PKG_CONFIG" "$@"
EOF
    chmod +x "$fixture/pkg-shim/pkg-config"
    sed 's/"package":/"bundleMediaFramework": true, "package":/' "$manifest" > "$fixture/media.json"
    PATH="$fixture/pkg-shim:$PATH" "$@" bundle appimage --input "$published" --manifest "$fixture/media.json" \
        --runtime "$runtime" --output "$fixture/Media.AppImage"
    (cd "$fixture/media-extract" && "$fixture/Media.AppImage" --appimage-extract > "$fixture/media-extract.log")
    media="$fixture/media-extract/squashfs-root"
    test -x "$media/usr/libexec/webkit/gst-plugin-scanner"
    test -n "$(find "$media/usr/lib/gstreamer-1.0" -name '*.so' -print -quit)"
    grep -F 'GST_PLUGIN_SCANNER_1_0=' "$media/AppRun"
    APPIMAGE_EXTRACT_AND_RUN=1 timeout -k 5s 90s "$fixture/Media.AppImage" --smoke --no-tray > "$fixture/media-run.log" 2>&1 || {
        cat "$fixture/media-run.log" >&2; exit 1;
    }
    grep '^PASS: ' "$fixture/media-run.log"
    echo "PASS: media AppImage scanner fallback and packaged startup at $fixture"
fi

# Optional real audio playback probe. Both package sources must already be local.
if [ -n "${SHARPITE_APPIMAGE_MEDIA_FEED:-}" ]; then
    : "${SHARPITE_APPIMAGE_MEDIA_VERSION:?Set SHARPITE_APPIMAGE_MEDIA_VERSION for the local Sharpite package.}"
    sh "$repo/eng/test-appimage-media.sh" "$SHARPITE_APPIMAGE_MEDIA_FEED" "$SHARPITE_APPIMAGE_MEDIA_VERSION" "$runtime" "$@"
fi
