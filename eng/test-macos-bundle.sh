#!/bin/sh
set -eu

input=${1:?usage: sh eng/test-macos-bundle.sh PUBLISHED_DIRECTORY CLI_COMMAND [CLI_ARGUMENTS...]}
shift
sample=samples/Sharpite.Demo/packaging/macos/app.json
work=$(mktemp -d artifacts/macos-bundle.XXXXXX)
work=$(cd "$work" && pwd -P)
app="$work/Sharpite Demo.app"
exe=Sharpite.Demo

printf '%s\n' 'A bundled resource' > "$work/help.txt"
cat > "$work/extra.plist" <<'EOF'
<?xml version="1.0" encoding="UTF-8"?>
<plist version="1.0"><dict><key>NSHumanReadableCopyright</key><string>Sharpite contributors</string></dict></plist>
EOF
"$@" icons src/Sharpite.Build/sharpite.png -o "$work/icons"
sed 's|"schemes":|"icon": "icons/icon.icns", "infoPlist": "extra.plist", "resources": ["help.txt"], "schemes":|' "$sample" > "$work/app.json"
"$@" bundle app --input "$input" --manifest "$work/app.json" --output "$app"
test -x "$app/Contents/MacOS/$exe"
cmp "$input/$exe" "$app/Contents/MacOS/$exe"
test ! -f "$input/libsharpite_native.dylib" || cmp "$input/libsharpite_native.dylib" "$app/Contents/MacOS/libsharpite_native.dylib"
test ! -f "$input/frontend/.sharpite-assets" || cmp "$input/frontend/.sharpite-assets" "$app/Contents/MacOS/frontend/.sharpite-assets"
cmp "$work/help.txt" "$app/Contents/Resources/help.txt"
cmp "$work/icons/icon.icns" "$app/Contents/Resources/AppIcon.icns"
grep -q '<string>AppIcon.icns</string>' "$app/Contents/Info.plist"
grep -q '<string>org.sharpite.demo</string>' "$app/Contents/Info.plist"
grep -q '<string>sharpite-demo</string>' "$app/Contents/Info.plist"
grep -q '<key>NSHumanReadableCopyright</key>' "$app/Contents/Info.plist"
grep -q '<key>CFBundleDocumentTypes</key>' "$app/Contents/Info.plist"
grep -q '<key>UTExportedTypeDeclarations</key>' "$app/Contents/Info.plist"
grep -q '<string>spdoc</string>' "$app/Contents/Info.plist"

if "$@" bundle app --input "$input" --manifest "$work/app.json" --output "$app" > "$work/rejected.log" 2>&1; then
    echo 'The bundler overwrote an existing application.' >&2
    exit 1
fi
grep -q 'already exists' "$work/rejected.log"
ln -s "$(cd "$input" && pwd -P)" "$work/publish-alias"
if "$@" bundle app --input "$input" --manifest "$work/app.json" --output "$work/publish-alias/nested.app" > "$work/rejected.log" 2>&1; then
    echo 'The bundler wrote into its own input through an alias.' >&2
    exit 1
fi
grep -q 'outside the input directory' "$work/rejected.log"
mkdir "$work/wrong-platform"
printf 'This file is not a Mach-O executable.\n' > "$work/wrong-platform/$exe"
if "$@" bundle app --input "$work/wrong-platform" --manifest "$work/app.json" --output "$work/Wrong.app" > "$work/rejected.log" 2>&1; then
    echo 'The bundler accepted an application without a macOS apphost.' >&2
    exit 1
fi
grep -q '64-bit x64 or ARM64 Mach-O executable' "$work/rejected.log"

if [ "$(uname -s)" != Darwin ]; then
    echo 'PASS: app bundle layout, resource copy, metadata and overwrite protection'
    exit 0
fi

iconutil -c iconset "$app/Contents/Resources/AppIcon.icns" -o "$work/decoded.iconset"
test -s "$work/decoded.iconset/icon_512x512@2x.png"
sh eng/macos/test-sign.sh "$app"
mount="$work/mounted"
mkdir "$mount"
mounted=0
detach() {
    if [ "$mounted" -eq 1 ]; then hdiutil detach "$mount" -quiet; fi
}
trap detach EXIT

install="$work/Applications/Sharpite Demo.app"
mkdir "$work/Applications"
document="$work/Open with spaces #1.spdoc"
printf 'A Sharpite document\n' > "$document"
launch() {
    launch_name=$1
    : > "$work/$launch_name.stdout"
    : > "$work/$launch_name.stderr"
    /usr/bin/open -n -W -a "$install" --stdout "$work/$launch_name.stdout" \
        --stderr "$work/$launch_name.stderr" -u 'sharpite-demo://open/package' \
        --args --smoke --no-tray --test-packaged-activation
    if ! grep '^PASS: ' "$work/$launch_name.stdout"; then
        cat "$work/$launch_name.stdout" "$work/$launch_name.stderr" >&2
        return 1
    fi
}
open_document() {
    : > "$work/document.stdout"
    : > "$work/document.stderr"
    /usr/bin/open -n -W -a "$install" --stdout "$work/document.stdout" \
        --stderr "$work/document.stderr" "$document" --args --smoke --no-tray --test-file-activation
    if ! grep '^PASS: ' "$work/document.stdout"; then
        cat "$work/document.stdout" "$work/document.stderr" >&2
        return 1
    fi
}

plist="$app/Contents/Info.plist"
plutil -lint "$plist"
test "$(plutil -extract CFBundleExecutable raw -o - "$plist")" = "$exe"
test "$(plutil -extract CFBundleURLTypes.0.CFBundleURLSchemes.0 raw -o - "$plist")" = sharpite-demo
test "$(plutil -extract CFBundleDocumentTypes.0.LSItemContentTypes.0 raw -o - "$plist")" = org.sharpite.demo.spdoc
test "$(plutil -extract UTExportedTypeDeclarations.0.UTTypeIdentifier raw -o - "$plist")" = org.sharpite.demo.spdoc
test "$(plutil -extract LSMinimumSystemVersion raw -o - "$plist")" != ''
ditto "$app" "$install"
launch initial
open_document

sed 's/"1.0.0"/"1.0.1"/' "$work/app.json" > "$work/update.json"
mkdir "$work/update"
update="$work/update/Sharpite Demo.app"
dmg="$work/Sharpite Demo.dmg"
"$@" bundle app --input "$input" --manifest "$work/update.json" --output "$update"
"$@" bundle dmg --input "$update" --output "$dmg" --volume-name 'Sharpite Demo update'
hdiutil verify "$dmg" -quiet
SHARPITE_SIGN_IDENTITY=- sh eng/macos/sign.sh dmg "$dmg" "$work/Signed.dmg"
hdiutil verify "$work/Signed.dmg" -quiet
hdiutil attach "$dmg" -readonly -nobrowse -mountpoint "$mount" -quiet
mounted=1
test "$(readlink "$mount/Applications")" = /Applications
mv "$install" "$work/Previous release.app"
ditto "$mount/Sharpite Demo.app" "$install"
hdiutil detach "$mount" -quiet
mounted=0
test "$(plutil -extract CFBundleShortVersionString raw -o - "$install/Contents/Info.plist")" = 1.0.1
launch upgraded
open_document
mv "$install" "$work/Removed release.app"
test ! -e "$install"
echo 'PASS: app bundle and mounted DMG installed, launched, upgraded and removed in an isolated folder'
