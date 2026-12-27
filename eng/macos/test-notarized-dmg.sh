#!/bin/sh
set -eu

dmg=${1:?usage: sh eng/macos/test-notarized-dmg.sh SIGNED_NOTARIZED_DMG}
if [ "$(uname -s)" != Darwin ]; then
    echo 'This check requires macOS and was not run on this host.' >&2
    exit 2
fi
if [ ! -f "$dmg" ]; then
    echo "DMG does not exist: $dmg" >&2
    exit 1
fi
dmg=$(cd "$(dirname "$dmg")" && printf '%s/%s\n' "$(pwd -P)" "$(basename "$dmg")")
export LC_ALL=C

work=$(mktemp -d "${TMPDIR:-/tmp}/sharpite-notarized-dmg.XXXXXX")
mount="$work/mounted"
mkdir "$mount"
mounted=0
cleanup() {
    status=$?
    trap - EXIT
    if [ "$mounted" -eq 1 ] && ! hdiutil detach "$mount" -quiet; then
        echo "Could not detach the qualification mount: $mount" >&2
        exit 1
    fi
    rm -f "$work/signature.txt" "$work/assess-dmg.txt" "$work/assess-app.txt"
    rmdir "$mount" "$work"
    exit "$status"
}
trap cleanup EXIT
trap 'exit 130' INT
trap 'exit 143' HUP TERM

assess_notarized() {
    log=$1
    shift
    if ! spctl --assess --verbose=4 "$@" > "$log" 2>&1 ||
        ! grep -Fxq 'source=Notarized Developer ID' "$log"; then
        cat "$log" >&2
        return 1
    fi
}

hdiutil verify "$dmg" -quiet
codesign --verify --strict --verbose=2 "$dmg"
xcrun stapler validate "$dmg"
assess_notarized "$work/assess-dmg.txt" --type open --context context:primary-signature "$dmg"
hdiutil attach "$dmg" -readonly -nobrowse -mountpoint "$mount" -quiet
mounted=1

app=
for candidate in "$mount"/*.app; do
    [ -d "$candidate" ] && [ ! -L "$candidate" ] || continue
    if [ -n "$app" ]; then
        echo 'Expected exactly one top-level application bundle.' >&2
        exit 1
    fi
    app=$candidate
done
if [ -z "$app" ]; then
    echo 'The disk image has no top-level application bundle.' >&2
    exit 1
fi

codesign --verify --deep --strict --verbose=2 "$app"
signature="$work/signature.txt"
codesign --display --verbose=4 "$app" > /dev/null 2> "$signature"
grep -q '^Authority=Developer ID Application: ' "$signature"
if grep -q '^Signature=adhoc$' "$signature"; then
    echo 'Ad-hoc signatures are not accepted by this notarized-DMG check.' >&2
    exit 1
fi

assess_notarized "$work/assess-app.txt" --type execute "$app"

echo 'PASS: signed, stapled and Gatekeeper-accepted Developer ID DMG and app'
