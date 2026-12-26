#!/bin/sh
set -eu
if [ "$(uname -s)" != Darwin ]; then echo 'Signing requires macOS.' >&2; exit 1; fi
if [ "$#" -ne 3 ]; then echo 'Usage: SHARPITE_SIGN_IDENTITY=IDENTITY sh sign.sh app|dmg INPUT NEW_OUTPUT' >&2; exit 2; fi
mode=$1; input=$2; output=$3
identity=${SHARPITE_SIGN_IDENTITY:?Set SHARPITE_SIGN_IDENTITY to a signing identity or - for ad-hoc signing.}
test ! -e "$output" && test ! -L "$output" || { echo 'Output already exists.' >&2; exit 1; }
parent=$(cd "$(dirname "$output")" && pwd -P)
dest="$parent/$(basename "$output")"
case "$mode" in
  app)
    source=$(cd "$input" && pwd -P)
    case "$source" in *.app) ;; *) echo 'Input must be an app bundle.' >&2; exit 1 ;; esac
    case "$dest" in *.app) ;; *) echo 'Output must end in .app.' >&2; exit 1 ;; esac
    case "$dest/" in "$source/"*) echo 'Output must be outside the input.' >&2; exit 1 ;; esac
    test -f "$source/Contents/Info.plist" && test -d "$source/Contents/MacOS" || { echo 'Invalid application bundle.' >&2; exit 1; }
    if [ -n "$(find "$source/Contents" \( -type l -o -name '*.framework' -o -name '*.app' -o -name '*.xpc' -o -name '*.appex' -o -name '*.bundle' \) -print -quit)" ]; then
      echo 'Nested bundles and symlinks require a custom signing workflow.' >&2; exit 1
    fi
    if ! find "$source/Contents" -exec sh -c 'for f do case "$f" in *"
"*) exit 1 ;; esac; done' sh {} +; then echo 'Newline in input path.' >&2; exit 1; fi
    exe=$(plutil -extract CFBundleExecutable raw -o - "$source/Contents/Info.plist")
    case "$exe" in ''|*[!A-Za-z0-9._-]*|.*) echo 'Invalid executable name.' >&2; exit 1 ;; esac
    test -f "$source/Contents/MacOS/$exe" || { echo 'Missing app executable.' >&2; exit 1; }
    # macOS treats everything in this directory as nested code, including managed DLLs.
    find "$source/Contents/MacOS" -type f -print | while IFS= read -r candidate; do
      file -b "$candidate" | grep -q 'Mach-O' || {
        echo "Non-native file in Contents/MacOS: $candidate. Publish single-file or Native AOT with embedded assets." >&2
        exit 1
      }
    done
    if [ -n "${SHARPITE_SIGN_ENTITLEMENTS:-}" ]; then plutil -lint "$SHARPITE_SIGN_ENTITLEMENTS" >/dev/null; fi
    ditto "$source" "$dest"
    # Sign nested standalone code before the outer bundle. Entitlements apply to the app executable.
    find "$dest/Contents" -type f -print | LC_ALL=C sort | while IFS= read -r candidate; do
      [ "$candidate" = "$dest/Contents/MacOS/$exe" ] && continue
      if file -b "$candidate" | grep -q 'Mach-O'; then
        if [ "$identity" = - ]; then codesign --force --sign - --timestamp=none --options runtime "$candidate"
        else codesign --force --sign "$identity" --timestamp --options runtime "$candidate"; fi
      fi
    done
    set -- --force --sign "$identity" --options runtime
    if [ "$identity" = - ]; then set -- "$@" --timestamp=none; else set -- "$@" --timestamp; fi
    if [ -n "${SHARPITE_SIGN_ENTITLEMENTS:-}" ]; then set -- "$@" --entitlements "$SHARPITE_SIGN_ENTITLEMENTS"; fi
    codesign "$@" "$dest"
    codesign --verify --deep --strict --verbose=2 "$dest"
    ;;
  dmg)
    case "$input:$output" in *.dmg:*.dmg) ;; *) echo 'Input and output must be DMG files.' >&2; exit 1 ;; esac
    test -f "$input" && test ! -L "$input" || { echo 'Invalid DMG.' >&2; exit 1; }
    ditto "$input" "$dest"
    if [ "$identity" = - ]; then codesign --force --sign - --timestamp=none "$dest"
    else codesign --force --sign "$identity" --timestamp "$dest"; fi
    codesign --verify --strict --verbose=2 "$dest"
    ;;
  *) echo 'Mode must be app or dmg.' >&2; exit 2 ;;
esac
echo "Signed copy: $dest"
