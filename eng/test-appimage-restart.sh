#!/bin/sh
# Package and exercise the apphost from test-restart.ps1 -BuildOnly.
set -eu
published=${1:?usage: sh eng/test-appimage-restart.sh PUBLISHED_RESTART_DIRECTORY RUNTIME CLI_COMMAND [CLI_ARGUMENTS...]}
runtime=${2:?Pass a verified AppImage type 2 runtime.}
shift 2
test "$#" -gt 0

repo=$(CDPATH= cd -- "$(dirname -- "$0")/.." && pwd)
fixture=$(mktemp -d "${TMPDIR:-/tmp}/sharpite-appimage-restart.XXXXXX")
suffix=${fixture##*.}
status="$fixture/state-$suffix"
cat > "$fixture/manifest.json" <<EOF
{
  "package": "sharpite-restart-probe",
  "version": "1.0.0",
  "name": "Sharpite Restart Probe",
  "executable": "RestartProbe",
  "icon": "$repo/src/Sharpite.Build/sharpite.png"
}
EOF
image="$fixture/Sharpite Restart.AppImage"

"$@" bundle appimage --input "$published" --manifest "$fixture/manifest.json" --runtime "$runtime" --output "$image"
mkdir "$status" "$fixture/launch"
export XDG_DATA_HOME="$fixture/data" XDG_CONFIG_HOME="$fixture/config" XDG_CACHE_HOME="$fixture/cache"
if [ "${SHARPITE_APPIMAGE_TEST_FUSE:-0}" = '1' ]; then
    unset APPIMAGE_EXTRACT_AND_RUN
else
    export APPIMAGE_EXTRACT_AND_RUN=1
fi
cd "$fixture/launch"
LD_DEBUG=libs timeout -k 5s 45s "$image" "$status" "$fixture/launch" 'file with spaces' '' 'quoted "value"' \
  'probe://open/12' appimage > "$fixture/run.log" 2>&1 || {
    grep -Ei 'error|failed|not found|bwrap|WebKitWebProcess' "$fixture/run.log" | tail -60 >&2
    exit 1
  }
for _ in $(seq 1 50); do
    if [ -f "$status/pass" ] || [ -f "$status/error" ]; then break; fi
    sleep 1
done
if [ ! -f "$status/pass" ]; then
    test ! -f "$status/error" || cat "$status/error" >&2
    grep -Ei 'error|failed|not found|bwrap|WebKitWebProcess' "$fixture/run.log" | tail -60 >&2
    exit 1
fi
if [ "${SHARPITE_APPIMAGE_TEST_FUSE:-0}" = '1' ]; then
    mounts=$(grep -o '/tmp/\.mount_[^/]*/usr/lib/libwebkit2gtk-4.1.so.0' "$fixture/run.log" | sort -u)
    test "$(printf '%s\n' "$mounts" | wc -l)" -eq 2
fi
echo "PASS: relaunched the AppImage and restored arguments, working directory and stored data at $fixture"
