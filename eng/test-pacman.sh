#!/bin/sh
# Verify a package on an Arch build host without installing into the host root.
set -eu
published=${1:?usage: sh eng/test-pacman.sh PUBLISHED_DIRECTORY CLI_COMMAND [CLI_ARGUMENTS...]}
shift
test "$#" -gt 0

repo=$(CDPATH= cd -- "$(dirname -- "$0")/.." && pwd)
fixture=$(mktemp -d "${TMPDIR:-/tmp}/sharpite-pacman-test.XXXXXX")
root="$fixture/install"
mkdir -p "$root/var/lib/pacman" "$fixture/publish input" "$fixture/data" "$fixture/config" "$fixture/cache" \
    "$fixture/extra inputs/tree/sharpite-extras"
cp -a "$published/." "$fixture/publish input/"
cp "$repo/src/Sharpite.Build/sharpite.png" "$fixture/icon.png"
cp "$repo/LICENSE" "$fixture/LICENSE"
printf 'Package test changelog\n' > "$fixture/changes.txt"
printf 'post_install() { :; }\n' > "$fixture/probe.install"
printf 'An extra Arch package file\n' > "$fixture/extra inputs/Read me.txt"
printf '#!/bin/sh\nexit 0\n' > "$fixture/extra inputs/tree/sharpite-extras/helper"
chmod 700 "$fixture/extra inputs/tree/sharpite-extras/helper"
manifest="$repo/samples/Sharpite.Demo/packaging/linux/pacman.json"
sed -e 's|../../../../src/Sharpite.Build/sharpite.png|icon.png|' -e 's|../../../../LICENSE|LICENSE|' \
    -e '/"homepage"/a\  "changelog": "changes.txt",\n  "installScript": "probe.install",\n  "maintainer": "Test Maintainer <test@example.invalid>",' \
    -e '/"homepage"/a\  "files": {"/usr/share/sharpite-extras/Read me.txt":"extra inputs/Read me.txt","usr/share":"extra inputs/tree"},' \
    "$manifest" > "$fixture/package.json"
sed 's/"version": "1.0.0"/"version": "1.0.1"/' "$fixture/package.json" > "$fixture/upgrade.json"
"$@" icons "$fixture/icon.png" --output "$fixture/generated" --name sharpite-demo
sed 's|"icon": "icon.png"|"icon": "generated/hicolor"|' "$fixture/package.json" > "$fixture/hicolor.json"
"$@" bundle pacman --recipe-only --input "$fixture/publish input" --manifest "$fixture/hicolor.json" --output "$fixture/hicolor-recipe"
bsdtar -tf "$fixture/hicolor-recipe/sharpite-demo-bin-1.0.0-1-$(uname -m).tar.gz" > "$fixture/hicolor-files.txt"
for size in 16 24 32 48 64 128 256 512 1024; do
    grep -Fx "payload/usr/share/icons/hicolor/${size}x${size}/apps/sharpite-demo.png" "$fixture/hicolor-files.txt"
done
grep -Fx 'payload/usr/share/pixmaps/sharpite-demo.png' "$fixture/hicolor-files.txt"
printf 'Only in the original package\n' > "$fixture/publish input/obsolete.txt"

first="$fixture/initial release"
"$@" bundle pacman --input "$fixture/publish input" --manifest "$fixture/package.json" --output "$first"
package=$(find "$first" -maxdepth 1 -name '*.pkg.tar.*' -print)
test -f "$package"
test "$(pacman -Qp "$package")" = 'sharpite-demo-bin 1.0.0-1'
grep -F 'pkgname = sharpite-demo-bin' "$first/.SRCINFO"
grep -F 'depends = webkit2gtk-4.1' "$first/.SRCINFO"
grep -F 'options = !strip' "$first/.SRCINFO"
grep -F 'changelog = sharpite-demo-bin.changelog' "$first/.SRCINFO"
grep -F 'install = sharpite-demo-bin.install' "$first/.SRCINFO"
grep -Fx '# Maintainer: Test Maintainer <test@example.invalid>' "$first/PKGBUILD"
bsdtar -tvf "$first/sharpite-demo-bin-1.0.0-1-$(uname -m).tar.gz" 'payload/usr/share/licenses/sharpite-demo-bin/LICENSE' |
    grep -E '^-rw-r--r--[[:space:]]+[0-9]+[[:space:]]+root[[:space:]]+root[[:space:]]'
if "$@" bundle pacman --input "$fixture/publish input" --manifest "$fixture/package.json" --output "$first" > "$fixture/overwrite.log" 2>&1; then
    echo 'Expected the original package output to be preserved.' >&2
    exit 1
fi
grep -F 'Package output already exists' "$fixture/overwrite.log"
ln -s "$fixture/publish input" "$fixture/publish alias"
if "$@" bundle pacman --input "$fixture/publish input" --manifest "$fixture/package.json" \
    --output "$fixture/publish alias/nested" > "$fixture/nested.log" 2>&1; then
    echo 'The bundler wrote into its publish input through a directory alias.' >&2
    exit 1
fi
grep -F 'outside the input directory' "$fixture/nested.log"

# Exercise a publishable source declaration without contacting the placeholder URL.
sed '/"homepage"/a\  "sourceUrl": "https://example.invalid/releases/demo.tar.gz",' "$fixture/package.json" > "$fixture/recipe.json"
recipe="$fixture/recipe"
"$@" bundle pacman --recipe-only --input "$fixture/publish input" --manifest "$fixture/recipe.json" --output "$recipe"
grep -F '::https://example.invalid/releases/demo.tar.gz' "$recipe/.SRCINFO"
test -z "$(find "$recipe" -maxdepth 1 -name '*.pkg.tar.*' -print)"
(cd "$recipe" && makepkg --verifysource --nodeps)
archive=$(find "$recipe" -maxdepth 1 -name '*.tar.gz' -print)
printf '\nmodified\n' >> "$archive"
if (cd "$recipe" && makepkg --verifysource --nodeps) > "$fixture/rejected-source.log" 2>&1; then
    echo 'makepkg accepted a modified archive.' >&2
    exit 1
fi
grep -F 'FAILED' "$fixture/rejected-source.log"

check_custom_files() {
    archive_path=$1
    content_path=$2
    bsdtar -tf "$archive_path" > "$fixture/custom-files.txt"
    for file in 'Read me.txt' helper; do
        pattern="$content_path/$file"
        entry=$(grep -Fx -e "$pattern" -e "./$pattern" "$fixture/custom-files.txt")
        bsdtar -xOf "$archive_path" "$entry" > "$fixture/custom-file"
        if [ "$file" = helper ]; then
            cmp "$fixture/extra inputs/tree/sharpite-extras/helper" "$fixture/custom-file"
            bsdtar -tvf "$archive_path" "$entry" | grep -Eq '^-rwxr--r--[[:space:]]'
        else
            cmp "$fixture/extra inputs/Read me.txt" "$fixture/custom-file"
        fi
    done
}

check_custom_files "$first/sharpite-demo-bin-1.0.0-1-$(uname -m).tar.gz" 'payload/usr/share/sharpite-extras'
check_custom_files "$package" 'usr/share/sharpite-extras'

expect_files_rejection() {
    name=$1
    files=$2
    diagnostic=$3
    shift 3
    {
        sed -e '/"files":/d' -e '$d' "$fixture/package.json"
        printf '  ,"files": %s\n}\n' "$files"
    } > "$fixture/rejected-files.json"
    if "$@" bundle pacman --recipe-only --input "$fixture/publish input" \
        --manifest "$fixture/rejected-files.json" --output "$fixture/$name" > "$fixture/$name.log" 2>&1; then
        echo "Expected Arch package files rejection for $name." >&2
        exit 1
    fi
    grep -Fq "$diagnostic" "$fixture/$name.log"
    test ! -e "$fixture/$name"
}

mkdir -p "$fixture/overlap-source/work"
ln -s 'overlap-source/work' "$fixture/files-overlap"
expect_files_rejection reserved '{"/.INSTALL/child":"extra inputs/Read me.txt"}' 'reserved for package metadata' "$@"
expect_files_rejection license-collision '{"/usr/share/licenses/sharpite-demo-bin/LICENSE":"extra inputs/Read me.txt"}' 'conflicts with an existing entry' "$@"
expect_files_rejection link-destination '{"/usr/bin/sharpite-demo/child":"extra inputs/Read me.txt"}' 'conflicts with an existing entry' "$@"
expect_files_rejection files-traversal '{"../escape":"extra inputs/Read me.txt"}' 'Use an Arch package path' "$@"
expect_files_rejection files-overlap-source '{"/usr/share/unsafe":"overlap-source"}' 'Write the package outside the input directory' \
    env TMPDIR="$fixture/files-overlap" "$@"
echo "PASS: Arch package and source archive contain the exact custom files and modes at $fixture"
if [ "${SHARPITE_PACMAN_BUILD_ONLY:-0}" = 1 ]; then exit 0; fi

manage_package() {
    if [ "${SHARPITE_PACMAN_TEST_USE_SUDO:-0}" = '1' ]; then
        set -- sudo pacman --config "$fixture/pacman.conf" --root "$root" --logfile "$fixture/pacman.log" "$@"
    else
        set -- unshare --user --map-root-user pacman --config "$fixture/pacman.conf" --root "$root" --logfile "$fixture/pacman.log" "$@"
    fi
    LC_ALL=C "$@"
}
cat > "$fixture/pacman.conf" <<'EOF'
[options]
Architecture = auto
LocalFileSigLevel = Optional
EOF
manage_package -Udd --noscriptlet --noconfirm "$package"
test -f "$root/usr/lib/sharpite-demo/obsolete.txt"
test -f "$root/usr/share/licenses/sharpite-demo-bin/LICENSE"
cmp "$published/Sharpite.Demo" "$root/usr/lib/sharpite-demo/Sharpite.Demo"
cmp "$published/libsharpite_native.so" "$root/usr/lib/sharpite-demo/libsharpite_native.so"
grep -Fx 'Exec=/usr/bin/sharpite-demo %U' "$root/usr/share/applications/sharpite-demo.desktop"
grep -Fx 'MimeType=application/vnd.sharpite.demo;x-scheme-handler/sharpite-demo;' "$root/usr/share/applications/sharpite-demo.desktop"

unlink "$fixture/publish input/obsolete.txt"
upgrade="$fixture/upgrade release"
"$@" bundle pacman --input "$fixture/publish input" --manifest "$fixture/upgrade.json" --output "$upgrade"
updated=$(find "$upgrade" -maxdepth 1 -name '*.pkg.tar.*' -print)
test -f "$updated"
manage_package -Udd --noscriptlet --noconfirm "$updated"
test "$(manage_package -Q sharpite-demo-bin)" = 'sharpite-demo-bin 1.0.1-1'
test ! -e "$root/usr/lib/sharpite-demo/obsolete.txt"
export XDG_DATA_HOME="$fixture/data" XDG_CONFIG_HOME="$fixture/config" XDG_CACHE_HOME="$fixture/cache"
export DOTNET_BUNDLE_EXTRACT_BASE_DIR="$fixture/dotnet"
if ! timeout -k 5s 90s "$root/usr/bin/sharpite-demo" --smoke --no-tray \
    --test-packaged-activation 'sharpite-demo://open/package' > "$fixture/launch.log" 2>&1; then
    cat "$fixture/launch.log" >&2
    exit 1
fi
grep '^PASS: ' "$fixture/launch.log"
. "$repo/eng/test-linux-file-association.sh"
check_file_association "$root" "$fixture"

manage_package -Rdd --noscriptlet --noconfirm sharpite-demo-bin
test ! -e "$root/usr/lib/sharpite-demo"
test ! -L "$root/usr/bin/sharpite-demo"
test ! -e "$root/usr/share/applications/sharpite-demo.desktop"
test ! -e "$root/usr/share/mime/packages/sharpite-demo.xml"
echo "PASS: Arch package, AUR recipe, install, document launch, upgrade and removal evidence at $fixture"
