#!/bin/sh
set -eu
if [ "$(uname -s)" != Darwin ]; then echo 'macOS and Xcode command line tools are required.' >&2; exit 1; fi
if [ "$#" -ne 3 ]; then echo 'Usage: assemble-universal.sh ARM_APP X64_APP NEW_OUTPUT.app' >&2; exit 2; fi
arm=$(cd "$1" && pwd -P)
x64=$(cd "$2" && pwd -P)
out=$3
case "$out" in *.app) ;; *) echo 'Output must end in .app.' >&2; exit 1 ;; esac
test ! -e "$out" && test ! -L "$out" || { echo 'Output already exists.' >&2; exit 1; }
parent=$(cd "$(dirname "$out")" && pwd -P)
dest="$parent/$(basename "$out")"
case "$dest/" in "$arm/"*|"$x64/"*) echo 'Output must be outside both inputs.' >&2; exit 1 ;; esac
for app in "$arm" "$x64"; do
  test -f "$app/Contents/Info.plist" && test -d "$app/Contents/MacOS" && test -d "$app/Contents/Resources" || { echo 'Invalid input app.' >&2; exit 1; }
  if [ -n "$(find "$app/Contents" \( -type l -o -name '*.dSYM' -o -name '*.dll' -o -name '*.deps.json' -o -name '*.runtimeconfig.json' -o -name '_CodeSignature' \) -print -quit)" ]; then
    echo 'Only unsigned Native AOT bundles without symlinks, managed assemblies or dSYMs are supported.' >&2; exit 1
  fi
  if ! find "$app/Contents" -exec sh -c 'for f do case "$f" in *"
"*) exit 1 ;; esac; done' sh {} +; then echo 'Newline in input path.' >&2; exit 1; fi
done
cmp -s "$arm/Contents/Info.plist" "$x64/Contents/Info.plist" || { echo 'Input bundle metadata must match.' >&2; exit 1; }
exe=$(plutil -extract CFBundleExecutable raw -o - "$arm/Contents/Info.plist")
case "$exe" in ''|*[!A-Za-z0-9._-]*|.*) echo 'Invalid executable name.' >&2; exit 1 ;; esac
for arch in arm64 x86_64; do
  if [ "$arch" = arm64 ]; then app=$arm; else app=$x64; fi
  test -f "$app/Contents/MacOS/$exe" || { echo 'Missing app executable.' >&2; exit 1; }
  lipo -verify_arch "$arch" "$app/Contents/MacOS/$exe"
  if strings "$app/Contents/MacOS/$exe" | grep -Eq 'libhostfxr\.dylib|DOTNET_BUNDLE'; then echo 'Managed apphosts are not supported; publish Native AOT.' >&2; exit 1; fi
done
# Require matching paths and matching non-Mach-O content in both directions.
for side in arm x64; do
  if [ "$side" = arm ]; then source=$arm; other=$x64; else source=$x64; other=$arm; fi
  (cd "$source" && find Contents -print) | while IFS= read -r path; do
    test -e "$other/$path" || { echo "Missing matching path: $path" >&2; exit 1; }
    if [ -d "$source/$path" ]; then test -d "$other/$path" || exit 1; continue; fi
    test -f "$source/$path" && test -f "$other/$path" || { echo "Unsupported input: $path" >&2; exit 1; }
    if file -b "$source/$path" | grep -q 'Mach-O'; then
      file -b "$other/$path" | grep -q 'Mach-O' || { echo "Mismatched Mach-O: $path" >&2; exit 1; }
    else
      cmp -s "$source/$path" "$other/$path" || { echo "Different resource: $path" >&2; exit 1; }
    fi
  done
done
mkdir "$dest"
ditto "$arm/Contents" "$dest/Contents"
(cd "$arm" && find Contents -type f -print) | while IFS= read -r path; do
  if file -b "$arm/$path" | grep -q 'Mach-O'; then
    lipo -verify_arch arm64 "$arm/$path"
    lipo -verify_arch x86_64 "$x64/$path"
    lipo -create "$arm/$path" "$x64/$path" -output "$dest/$path"
    codesign --force --sign - "$dest/$path"
  fi
done
chmod +x "$dest/Contents/MacOS/$exe"
codesign --force --sign - "$dest"
codesign --verify --deep --strict --verbose=2 "$dest"
lipo -verify_arch arm64 x86_64 "$dest/Contents/MacOS/$exe"
echo "Ad-hoc signed universal app: $dest"
