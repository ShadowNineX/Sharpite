#!/bin/sh
set -eu
if [ "$#" -ne 1 ]; then echo 'Usage: test-sign.sh DEMO_APP' >&2; exit 2; fi
root=$(CDPATH= cd -- "$(dirname -- "$0")/../.." && pwd -P)
source=$(cd "$1" && pwd -P)
mkdir -p "$root/artifacts"
work=$(mktemp -d "$root/artifacts/macos-sign.XXXXXXXX")
exe=$(plutil -extract CFBundleExecutable raw -o - "$source/Contents/Info.plist")
before=$(shasum -a 256 "$source/Contents/MacOS/$exe" | cut -d ' ' -f 1)
cat > "$work/entitlements.plist" <<'EOF'
<?xml version="1.0" encoding="UTF-8"?>
<!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
<plist version="1.0"><dict>
  <key>com.apple.security.cs.allow-jit</key><true/>
  <key>com.apple.security.cs.allow-unsigned-executable-memory</key><true/>
</dict></plist>
EOF
SHARPITE_SIGN_IDENTITY=- SHARPITE_SIGN_ENTITLEMENTS="$work/entitlements.plist" \
  sh "$root/eng/macos/sign.sh" app "$source" "$work/Signed.app"
codesign --verify --deep --strict --verbose=2 "$work/Signed.app"
after=$(shasum -a 256 "$source/Contents/MacOS/$exe" | cut -d ' ' -f 1)
test "$before" = "$after" || { echo 'Input executable changed.' >&2; exit 1; }
if SHARPITE_SIGN_IDENTITY=- sh "$root/eng/macos/sign.sh" app "$source" "$work/Signed.app" > "$work/rejected.log" 2>&1; then
  echo 'Signing overwrote an existing bundle.' >&2; exit 1
fi
: > "$work/stdout"; : > "$work/stderr"
/usr/bin/open -n -W -a "$work/Signed.app" --stdout "$work/stdout" --stderr "$work/stderr" --args --smoke --no-tray &
pid=$!
( sleep 90; kill "$pid" 2>/dev/null || : ) &
watchdog=$!
status=0
wait "$pid" || status=$?
kill "$watchdog" 2>/dev/null || :
wait "$watchdog" 2>/dev/null || :
cat "$work/stdout" "$work/stderr"
test "$status" -eq 0 || { echo 'Signed app failed or timed out.' >&2; exit 1; }
grep -F 'PASS: native webview, generated C# call, broadcast and typed frontend request' "$work/stdout" >/dev/null || {
  echo 'Signed app smoke marker missing.' >&2; exit 1;
}
echo "Ad-hoc signed app smoke passed; artifacts: $work"
