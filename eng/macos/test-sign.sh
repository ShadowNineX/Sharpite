#!/bin/sh
set -eu
if [ "$#" -ne 1 ]; then echo 'Usage: test-sign.sh DEMO_APP' >&2; exit 2; fi
root=$(CDPATH= cd -- "$(dirname -- "$0")/../.." && pwd -P)
. "$root/eng/macos/fixture-dmg.sh"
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
codesign --display --verbose=4 "$work/Signed.app" 2> "$work/signature.txt"
grep -Eq 'flags=0x[[:xdigit:]]+\(([^)]*,)?runtime([,)]|$)' "$work/signature.txt" || {
  echo 'The signed app does not have the hardened runtime flag.' >&2; exit 1;
}
codesign --display --entitlements - --xml "$work/Signed.app" > "$work/signed-entitlements.plist"
plutil -lint "$work/signed-entitlements.plist"
for entitlement in com.apple.security.cs.allow-jit com.apple.security.cs.allow-unsigned-executable-memory; do
  value=$(/usr/libexec/PlistBuddy -c "Print :$entitlement" "$work/signed-entitlements.plist")
  test "$value" = true || { echo "The signature is missing the enabled entitlement $entitlement." >&2; exit 1; }
done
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

image_stage() {
  stage=$1
  shift
  if "$@"; then return 0; else status=$?; fi
  printf 'Signed disk image stage failed (%s, exit %s). Artifacts: %s\n' "$stage" "$status" "$work" >&2
  return "$status"
}

# Qualify the signed disk image and its payload with local, ad-hoc signatures.
image_root="$work/image"
mount="$work/mounted"
mkdir "$image_root" "$mount"
image_stage 'copy signed app into image payload' ditto "$work/Signed.app" "$image_root/Signed.app"
unsigned="$work/Unsigned.dmg"
signed="$work/Signed.dmg"
# Size the staging volume for the logical payload plus filesystem overhead,
# independent of how much space the fixture's single-file app uses on disk.
find "$image_root" -type f -exec stat -f '%z' {} + > "$work/image-file-sizes.txt"
image_mib=$(awk '{ bytes += $1 } END { print int((bytes + 1048575) / 1048576) + 64 }' "$work/image-file-sizes.txt")
echo "Creating unsigned signing fixture with ${image_mib} MiB of volume capacity."
if image_stage 'create unsigned image' create_fixture_dmg "$unsigned" "$work" hdiutil create \
  -srcfolder "$image_root" -size "${image_mib}m" -format UDZO -volname 'Sharpite signing probe' "$unsigned"; then
  :
else
  image_status=$?
  df -k "$work" "${TMPDIR:-/tmp}" >&2 || :
  exit "$image_status"
fi
image_hash=$(shasum -a 256 "$unsigned" | cut -d ' ' -f 1)
SHARPITE_SIGN_IDENTITY=- image_stage 'sign disk image' sh "$root/eng/macos/sign.sh" dmg "$unsigned" "$signed"
test "$image_hash" = "$(shasum -a 256 "$unsigned" | cut -d ' ' -f 1)" || {
  echo 'Signing changed the input disk image.' >&2; exit 1;
}
image_stage 'verify disk image signature' codesign --verify --strict --verbose=2 "$signed"
image_stage 'verify disk image contents' hdiutil verify "$signed"
mounted=0
detach() {
  if [ "$mounted" -eq 1 ]; then image_stage 'detach signed image' hdiutil detach "$mount"; fi
}
trap detach EXIT
trap 'exit 130' INT
trap 'exit 143' TERM
image_stage 'mount signed image' hdiutil attach "$signed" -readonly -nobrowse -mountpoint "$mount"
mounted=1
image_stage 'verify mounted app signature' codesign --verify --deep --strict --verbose=2 "$mount/Signed.app"
image_stage 'compare mounted app executable' cmp "$work/Signed.app/Contents/MacOS/$exe" "$mount/Signed.app/Contents/MacOS/$exe"
image_stage 'compare mounted app metadata' cmp "$work/Signed.app/Contents/Info.plist" "$mount/Signed.app/Contents/Info.plist"
detach
mounted=0
echo 'PASS: ad-hoc hardened runtime and JIT entitlements, signed disk image and mounted signed app payload'
