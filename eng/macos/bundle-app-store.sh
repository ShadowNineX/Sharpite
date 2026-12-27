#!/bin/sh
set -eu

app=${1:?usage: SHARPITE_MAC_INSTALLER_IDENTITY='IDENTITY' sh eng/macos/bundle-app-store.sh APP_BUNDLE OUTPUT_PKG}
output=${2:?usage: SHARPITE_MAC_INSTALLER_IDENTITY='IDENTITY' sh eng/macos/bundle-app-store.sh APP_BUNDLE OUTPUT_PKG}
if [ "$(uname -s)" != Darwin ]; then
    echo 'App Store packaging requires macOS and the Xcode command line tools.' >&2
    exit 2
fi
identity=${SHARPITE_MAC_INSTALLER_IDENTITY:?Set SHARPITE_MAC_INSTALLER_IDENTITY to the existing Mac Installer Distribution identity.}
case "$app" in *.app) ;; *) echo 'Input must be an application bundle.' >&2; exit 1 ;; esac
case "$output" in *.pkg) ;; *) echo 'Output must end in .pkg.' >&2; exit 1 ;; esac
test -f "$app/Contents/Info.plist" || { echo 'Application bundle is missing Contents/Info.plist.' >&2; exit 1; }
test ! -e "$output" && test ! -L "$output" || { echo 'Output package already exists.' >&2; exit 1; }
app=$(cd "$app" && pwd -P)
output_dir=$(cd "$(dirname "$output")" && pwd -P)
output="$output_dir/$(basename "$output")"
export LC_ALL=C

work=$(mktemp -d "$output_dir/.sharpite-app-store.XXXXXX")
cleanup() {
    rm -f "$work/app-signature.txt" "$work/entitlements.plist" "$work/package-signature.txt" "$work/package.pkg"
    rmdir "$work"
}
trap cleanup EXIT
trap 'exit 130' INT
trap 'exit 143' HUP TERM

codesign --verify --deep --strict --verbose=2 "$app"
signature="$work/app-signature.txt"
codesign --display --verbose=4 "$app" > /dev/null 2> "$signature"
if ! grep -Eq '^Authority=(Apple Distribution|3rd Party Mac Developer Application): ' "$signature"; then
    echo 'The input app requires an App Store distribution signature.' >&2
    exit 1
fi

entitlements="$work/entitlements.plist"
codesign --display --entitlements - --xml "$app" > "$entitlements" 2>/dev/null
if [ "$(/usr/libexec/PlistBuddy -c 'Print :com.apple.security.app-sandbox' "$entitlements" 2>/dev/null)" != true ]; then
    echo 'The signed app requires the com.apple.security.app-sandbox entitlement.' >&2
    exit 1
fi

package="$work/package.pkg"
xcrun productbuild --sign "$identity" --component "$app" /Applications "$package"
package_signature="$work/package-signature.txt"
pkgutil --check-signature "$package" > "$package_signature"
if ! grep -Eq '^ *Status: signed by a certificate trusted by (macOS|Mac OS X)$' "$package_signature" ||
   ! grep -Eq '^ *1\. (3rd Party Mac Developer Installer|Mac Installer Distribution): ' "$package_signature"; then
    echo 'The package requires a trusted Mac Installer Distribution signature.' >&2
    exit 1
fi
mv -n "$package" "$output"
if [ -e "$package" ] || [ ! -f "$output" ]; then
    echo 'The verified package could not be published to the requested new path.' >&2
    exit 1
fi

echo "PASS: created and verified App Store package at $output"
