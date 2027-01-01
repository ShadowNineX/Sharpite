#!/bin/sh
set -eu

input=${1:?usage: sh eng/test-macos-bundle.sh PUBLISHED_DIRECTORY CLI_COMMAND [CLI_ARGUMENTS...]}
shift
sample=samples/Sharpite.Demo/packaging/macos/app.json
work=$(mktemp -d artifacts/macos-bundle.XXXXXX)
work=$(cd "$work" && pwd -P)
app="$work/Sharpite Demo.app"
exe=Sharpite.Demo
nonce=$(od -An -N4 -tu4 /dev/urandom | tr -d '[:space:]')
app_id="org.sharpite.demo.test$nonce"
scheme=sharpite-demo
extension="sp$nonce"
uti="$app_id.$extension"
smoke_extension="--smoke-document-extension=$extension"
payload="$work/publish"
sidecar=fixture-helper

mkdir "$payload"
cp -pR "$input/." "$payload/"
mkdir -p "$payload/sidecars"
printf '%s\n' 'A bundled sidecar fixture' > "$payload/sidecars/$sidecar"
printf '%s\n' 'A bundled resource' > "$work/help.txt"
mkdir -p "$work/fixture assets/catalog/entries"
printf '%s\n' 'Mapped guide with Unicode: Åland' > "$work/fixture assets/readme.txt"
printf '%s\n' '{"label":"Mapped catalog"}' > "$work/fixture assets/catalog/entries/sample.json"
cat > "$work/extra.plist" <<'EOF'
<?xml version="1.0" encoding="UTF-8"?>
<plist version="1.0"><dict><key>NSHumanReadableCopyright</key><string>Sharpite contributors</string></dict></plist>
EOF
"$@" icons src/Sharpite.Build/sharpite.png -o "$work/icons"
sed \
  -e "s|\"identifier\": \"org.sharpite.demo\"|\"identifier\": \"$app_id\"|" \
  -e "s|\"spdoc\"|\"$extension\"|g" \
  -e 's|"schemes":|"icon": "icons/icon.icns", "infoPlist": "extra.plist", "resources": ["help.txt"], "schemes":|' \
  "$sample" > "$work/legacy.json"
resource_manifest() {
    {
        printf '{\n  "resourceFiles": %s,\n' "$1"
        tail -n +2 "$work/legacy.json"
    } > "$2"
}
resource_manifest '{"guides/intro.txt":"fixture assets/readme.txt","guides/library":"fixture assets/catalog"}' "$work/app.json"
check_resources() {
    cmp "$work/help.txt" "$1/Contents/Resources/help.txt"
    cmp "$work/fixture assets/readme.txt" "$1/Contents/Resources/guides/intro.txt"
    cmp "$work/fixture assets/catalog/entries/sample.json" "$1/Contents/Resources/guides/library/entries/sample.json"
    test ! -e "$1/Contents/Resources/readme.txt"
    test ! -e "$1/Contents/Resources/catalog"
}
"$@" bundle app --input "$payload" --manifest "$work/app.json" --output "$app"
test -x "$app/Contents/MacOS/$exe"
cmp "$input/$exe" "$app/Contents/MacOS/$exe"
test ! -f "$input/libsharpite_native.dylib" || cmp "$input/libsharpite_native.dylib" "$app/Contents/MacOS/libsharpite_native.dylib"
test ! -f "$input/frontend/.sharpite-assets" || cmp "$input/frontend/.sharpite-assets" "$app/Contents/MacOS/frontend/.sharpite-assets"
check_resources "$app"
cmp "$payload/sidecars/$sidecar" "$app/Contents/MacOS/sidecars/$sidecar"
cmp "$work/icons/icon.icns" "$app/Contents/Resources/AppIcon.icns"
grep -q '<string>AppIcon.icns</string>' "$app/Contents/Info.plist"
grep -q "<string>$app_id</string>" "$app/Contents/Info.plist"
grep -q "<string>$scheme</string>" "$app/Contents/Info.plist"
grep -q '<key>NSHumanReadableCopyright</key>' "$app/Contents/Info.plist"
grep -q '<key>CFBundleDocumentTypes</key>' "$app/Contents/Info.plist"
grep -q '<key>UTExportedTypeDeclarations</key>' "$app/Contents/Info.plist"
grep -q "<string>$extension</string>" "$app/Contents/Info.plist"

reject_resources() {
    case_name=$1
    case_map=$2
    case_error=$3
    shift 3
    resource_manifest "$case_map" "$work/$case_name.json"
    "$@" bundle app --input "$payload" --manifest "$work/$case_name.json" --output "$work/$case_name.app" > "$work/$case_name.log" 2>&1 &
    case_pid=$!
    (
        delay=
        trap 'if [ -n "$delay" ]; then kill "$delay" 2>/dev/null || true; fi; exit 0' TERM
        sleep 15 &
        delay=$!
        wait "$delay"
        if kill -0 "$case_pid" 2>/dev/null; then
            printf 'The bundler timed out in resource rejection case %s.\n' "$case_name" > "$work/$case_name.timeout"
            kill -KILL "$case_pid" 2>/dev/null || true
        fi
    ) &
    watchdog=$!
    case_status=0
    wait "$case_pid" || case_status=$?
    kill "$watchdog" 2>/dev/null || true
    wait "$watchdog" 2>/dev/null || true
    if [ -e "$work/$case_name.timeout" ]; then
        cat "$work/$case_name.timeout" "$work/$case_name.log" >&2
        return 1
    fi
    if [ "$case_status" -eq 0 ]; then
        echo "The bundler accepted invalid mapped resources ($case_name)." >&2
        return 1
    fi
    grep -q "$case_error" "$work/$case_name.log" || { cat "$work/$case_name.log" >&2; return 1; }
    test ! -e "$work/$case_name.app"
}
reject_resources traversal '{"../outside.txt":"help.txt"}' 'destination component' "$@"
reject_resources absolute '{"/outside.txt":"help.txt"}' 'destination component' "$@"
reject_resources duplicate '{"guides/intro.txt":"help.txt","guides/intro.txt":"help.txt"}' 'Conflicting bundle resource destination' "$@"
reject_resources case-alias '{"guides/intro.txt":"help.txt","guides/Intro.txt":"help.txt"}' 'Conflicting bundle resource destination' "$@"
reject_resources normalized-alias '{"caf\u00e9.txt":"help.txt","cafe\u0301.txt":"help.txt"}' 'Conflicting bundle resource destination' "$@"
reject_resources parent-spelling '{"guides/intro.txt":"help.txt","Guides/next.txt":"help.txt"}' 'Conflicting bundle resource directory spelling' "$@"
reject_resources parent-conflict '{"guides":"fixture assets/catalog","guides/intro.txt":"help.txt"}' 'Conflicting bundle resource destination' "$@"
reject_resources legacy-conflict '{"HELP.txt/intro.txt":"help.txt"}' 'Conflicting bundle resource destination' "$@"
reject_resources icon-conflict '{"appicon.icns":"help.txt"}' 'Conflicting bundle resource destination' "$@"
mkdir "$work/linked-catalog"
ln -s sample.json "$work/linked-catalog/alias.json"
reject_resources source-link '{"guides/library":"linked-catalog"}' 'Refusing bundle input link' "$@"
mkdir "$work/fifo-catalog"
mkfifo "$work/direct-fifo" "$work/fifo-catalog/nested-fifo"
reject_resources direct-fifo '{"guides/content.txt":"direct-fifo"}' 'Expected a regular mapped bundle resource file' "$@"
reject_resources nested-fifo '{"guides/library":"fifo-catalog"}' 'Expected a regular mapped bundle resource file' "$@"
if "$@" bundle app --input "$payload" --manifest "$work/app.json" \
    --output "$work/fixture assets/catalog/nested.app" > "$work/resource-overlap.log" 2>&1; then
    echo 'The bundler wrote into a mapped resource directory.' >&2
    exit 1
fi
grep -q 'outside the input directory' "$work/resource-overlap.log"
test ! -e "$work/fixture assets/catalog/nested.app"
echo 'PASS: macOS bundle resource destinations, exact bytes and conflicting path rejection'

if "$@" bundle app --input "$payload" --manifest "$work/app.json" --output "$app" > "$work/rejected.log" 2>&1; then
    echo 'The bundler overwrote an existing application.' >&2
    exit 1
fi
grep -q 'already exists' "$work/rejected.log"
ln -s "$payload" "$work/publish-alias"
if "$@" bundle app --input "$payload" --manifest "$work/app.json" --output "$work/publish-alias/nested.app" > "$work/rejected.log" 2>&1; then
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
    echo 'PASS: app bundle layout, resource and sidecar copy, metadata and overwrite protection'
    exit 0
fi

iconutil -c iconset "$app/Contents/Resources/AppIcon.icns" -o "$work/decoded.iconset"
test -s "$work/decoded.iconset/icon_512x512@2x.png"
mount="$work/mounted"
mkdir "$mount"
mounted=0
detach() {
    if [ "$mounted" -eq 1 ]; then hdiutil detach "$mount" -quiet; fi
}
trap detach EXIT

install="$work/Applications/Sharpite Demo.app"
mkdir "$work/Applications"
document="$work/Open with spaces #1.$extension"
printf 'A Sharpite document\n' > "$document"
cat > "$work/default-application.swift" <<'EOF'
import AppKit

let document = URL(fileURLWithPath: CommandLine.arguments[1])
let expected = URL(fileURLWithPath: CommandLine.arguments[2]).resolvingSymlinksInPath()
let actual = NSWorkspace.shared.urlForApplication(toOpen: document)?.resolvingSymlinksInPath()
guard actual?.path == expected.path else {
    let message = "Unexpected default application: \(actual?.path ?? "none")\n"
    FileHandle.standardError.write(Data(message.utf8))
    exit(1)
}
EOF
launch() {
    launch_name=$1
    : > "$work/$launch_name.stdout"
    : > "$work/$launch_name.stderr"
    /usr/bin/open -n -W -a "$install" --stdout "$work/$launch_name.stdout" \
        --stderr "$work/$launch_name.stderr" -u "$scheme://open/package" \
        --args --smoke "$smoke_extension" --no-tray --test-packaged-activation \
        "--smoke-sidecar-bundle=$install"
    if ! grep -Fx 'OK: installed macOS bundle sidecar path and bytes' "$work/$launch_name.stdout" ||
        ! grep '^PASS: ' "$work/$launch_name.stdout"; then
        cat "$work/$launch_name.stdout" "$work/$launch_name.stderr" >&2
        return 1
    fi
}
open_document() {
    : > "$work/document.stdout"
    : > "$work/document.stderr"
    /usr/bin/open -n -W -a "$install" --stdout "$work/document.stdout" \
        --stderr "$work/document.stderr" "$document" --args --smoke "$smoke_extension" --no-tray --test-file-activation
    if ! grep '^PASS: ' "$work/document.stdout"; then
        cat "$work/document.stdout" "$work/document.stderr" >&2
        return 1
    fi
}
open_document_default() {
    phase=$1
    xcrun swift "$work/default-application.swift" "$document" "$install"
    : > "$work/$phase-default-document.stdout"
    : > "$work/$phase-default-document.stderr"
    /usr/bin/open -n -W --stdout "$work/$phase-default-document.stdout" \
        --stderr "$work/$phase-default-document.stderr" "$document" --args --smoke "$smoke_extension" --no-tray --test-file-activation
    if ! grep '^PASS: ' "$work/$phase-default-document.stdout"; then
        cat "$work/$phase-default-document.stdout" "$work/$phase-default-document.stderr" >&2
        return 1
    fi
}

plist="$app/Contents/Info.plist"
plutil -lint "$plist"
test "$(plutil -extract CFBundleExecutable raw -o - "$plist")" = "$exe"
test "$(plutil -extract CFBundleURLTypes.0.CFBundleURLSchemes.0 raw -o - "$plist")" = "$scheme"
test "$(plutil -extract CFBundleDocumentTypes.0.LSItemContentTypes.0 raw -o - "$plist")" = "$uti"
test "$(plutil -extract UTExportedTypeDeclarations.0.UTTypeIdentifier raw -o - "$plist")" = "$uti"
test "$(plutil -extract LSMinimumSystemVersion raw -o - "$plist")" != ''
ditto "$app" "$install"
check_resources "$install"
launch initial
open_document_default initial
open_document

sed 's/"1.0.0"/"1.0.1"/' "$work/app.json" > "$work/update.json"
mkdir "$work/update"
update="$work/update/Sharpite Demo.app"
dmg="$work/Sharpite Demo.dmg"
"$@" bundle app --input "$payload" --manifest "$work/update.json" --output "$update"
create_update_image() {
    image_attempt=1
    while :; do
        image_log="$work/create-image-$image_attempt.log"
        if LC_ALL=C "$@" bundle dmg --input "$update" --output "$dmg" --volume-name 'Sharpite Demo update' >"$image_log" 2>&1; then
            cat "$image_log"
            return 0
        else
            image_status=$?
        fi
        cat "$image_log" >&2
        if [ "$image_attempt" -ge 3 ] || [ -e "$dmg" ] || [ -L "$dmg" ] ||
            [ "$(tail -n 1 "$image_log")" != 'hdiutil: create failed - Resource busy' ]; then
            return "$image_status"
        fi
        echo "Disk image resource busy on attempt $image_attempt. Retrying in $image_attempt second(s)." >&2
        sleep "$image_attempt"
        image_attempt=$((image_attempt + 1))
    done
}
create_update_image "$@"
hdiutil verify "$dmg" -quiet
SHARPITE_SIGN_IDENTITY=- sh eng/macos/sign.sh dmg "$dmg" "$work/Signed.dmg"
hdiutil verify "$work/Signed.dmg" -quiet
hdiutil attach "$dmg" -readonly -nobrowse -mountpoint "$mount" -quiet
mounted=1
test "$(readlink "$mount/Applications")" = /Applications
check_resources "$mount/Sharpite Demo.app"
mv "$install" "$work/Previous release.app"
ditto "$mount/Sharpite Demo.app" "$install"
hdiutil detach "$mount" -quiet
mounted=0
test "$(plutil -extract CFBundleShortVersionString raw -o - "$install/Contents/Info.plist")" = 1.0.1
check_resources "$install"
launch upgraded
open_document_default upgraded
open_document
mv "$install" "$work/Removed release.app"
test ! -e "$install"
echo 'PASS: app bundle and mounted DMG installed, launched, upgraded and removed in an isolated folder'
