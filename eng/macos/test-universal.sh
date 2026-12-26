#!/bin/sh
set -eu
if [ "$#" -ne 2 ]; then echo 'Usage: test-universal.sh ARM_APP X64_APP' >&2; exit 2; fi
root=$(CDPATH= cd -- "$(dirname -- "$0")/../.." && pwd -P)
mkdir -p "$root/artifacts"
work=$(mktemp -d "$root/artifacts/macos-universal.XXXXXXXX")
app="$work/Universal.app"
sh "$root/eng/macos/assemble-universal.sh" "$1" "$2" "$app"
codesign --verify --deep --strict --verbose=2 "$app"
exe=$(plutil -extract CFBundleExecutable raw -o - "$app/Contents/Info.plist")
test -x "$app/Contents/MacOS/$exe"
find "$app/Contents" -type f -print | while IFS= read -r candidate; do
  if file -b "$candidate" | grep -q 'Mach-O'; then lipo "$candidate" -verify_arch arm64 x86_64; fi
done
if sh "$root/eng/macos/assemble-universal.sh" "$1" "$2" "$app" > "$work/rejected.log" 2>&1; then
  echo 'Assembler overwrote an existing app.' >&2; exit 1
fi
: > "$work/stdout"; : > "$work/stderr"
/usr/bin/open -n -W -a "$app" --stdout "$work/stdout" --stderr "$work/stderr" --args --smoke --no-tray &
pid=$!
( sleep 90; kill "$pid" 2>/dev/null || : ) &
watchdog=$!
status=0
wait "$pid" || status=$?
kill "$watchdog" 2>/dev/null || :
wait "$watchdog" 2>/dev/null || :
cat "$work/stdout" "$work/stderr"
test "$status" -eq 0 || { echo 'App launch failed or timed out.' >&2; exit 1; }
grep -F 'PASS: native webview, generated C# call, broadcast and typed frontend request' "$work/stdout" >/dev/null || {
  echo 'Smoke marker missing.' >&2; exit 1;
}
echo "Universal macOS smoke passed on $(uname -m); artifacts: $work"
