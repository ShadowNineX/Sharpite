#!/bin/sh
# Exercise RPM transactions in an isolated root. The host provides the runtime libraries.
set -eu
published=${1:?usage: sh eng/test-rpm.sh PUBLISHED_DIRECTORY CLI_COMMAND [CLI_ARGUMENTS...]}
shift
if [ "$#" -eq 0 ]; then
  echo 'Pass the sharpite executable or dotnet followed by the path to Sharpite.Cli.dll.' >&2
  exit 2
fi

repo=$(CDPATH= cd -- "$(dirname -- "$0")/.." && pwd)
fixture=$(mktemp -d "${TMPDIR:-/tmp}/sharpite-rpm-test.XXXXXX")
root="$fixture/install"
mkdir -p "$fixture/publish input" "$root" "$fixture/profile/data" "$fixture/profile/cache" "$fixture/profile/config"
cp -a "$published/." "$fixture/publish input/"
cp "$repo/src/Sharpite.Build/sharpite.png" "$fixture/icon.png"
manifest="$repo/samples/Sharpite.Demo/packaging/linux/rpm.json"
sed 's|\.\./\.\./\.\./\.\./src/Sharpite.Build/sharpite.png|icon.png|; s/"name": "Sharpite Demo"/"name": "Sharpite Demo 100% %{_arch}"/' "$manifest" > "$fixture/rpm.json"
sed 's/"release": "1"/"release": "2"/' "$fixture/rpm.json" > "$fixture/upgrade.json"
printf 'Only present in the first package\n' > "$fixture/publish input/obsolete.txt"
printf 'A bundled resource\n' > "$fixture/publish input/help.txt"

first="$fixture/sharpite demo.rpm"
"$@" bundle rpm --input "$fixture/publish input" --manifest "$fixture/rpm.json" --output "$first"
test "$(rpm -qp --qf '%{ARCH}' "$first")" = "$(uname -m)"
test "$(rpm -qp --qf '%{VERSION}-%{RELEASE}' "$first")" = '1.0.0-1'
test "$(rpm -qp --qf '%{SUMMARY}' "$first")" = 'Sharpite Demo 100% %{_arch}'
rpm -qpR "$first" > "$fixture/requires.txt"
grep -Fx 'webkit2gtk4.1' "$fixture/requires.txt"
grep -Fx 'gtk3' "$fixture/requires.txt"
rpm --checksig "$first"

"$@" icons "$fixture/icon.png" --output "$fixture/generated" --name sharpite-demo
sed 's|"icon": "icon.png"|"icon": "generated/hicolor"|' "$fixture/rpm.json" > "$fixture/hicolor.json"
"$@" bundle rpm --input "$fixture/publish input" --manifest "$fixture/hicolor.json" --output "$fixture/hicolor.rpm"
rpm -qpl "$fixture/hicolor.rpm" > "$fixture/hicolor-files.txt"
for size in 16 24 32 48 64 128 256 512 1024; do
  grep -Fx "/usr/share/icons/hicolor/${size}x${size}/apps/sharpite-demo.png" "$fixture/hicolor-files.txt"
done
grep -Fx '/usr/share/pixmaps/sharpite-demo.png' "$fixture/hicolor-files.txt"

if "$@" bundle rpm --input "$fixture/publish input" --manifest "$fixture/upgrade.json" --output "$first" > "$fixture/overwrite.log" 2>&1; then
  echo 'Expected the existing RPM to be preserved.' >&2
  exit 1
fi
grep -q 'Package already exists' "$fixture/overwrite.log"
test "$(rpm -qp --qf '%{VERSION}-%{RELEASE}' "$first")" = '1.0.0-1'

manage_package() {
  # RPM chroots for file transactions. A root-mapped user namespace confines
  # the privilege to this process. Disposable CI runners can use sudo instead.
  if [ "$(id -u)" -eq 0 ]; then
    rpm --root "$root" --dbpath /var/lib/rpm --noplugins "$@"
  elif [ "${SHARPITE_RPM_TEST_USE_SUDO:-0}" = '1' ]; then
    sudo rpm --root "$root" --dbpath /var/lib/rpm --noplugins "$@"
  else
    unshare --user --map-root-user rpm --root "$root" --dbpath /var/lib/rpm --noplugins "$@"
  fi
}
manage_package --initdb
# The test root has no distribution packages. Check declared dependencies above and use the host libraries at launch.
manage_package -i --nodeps "$first"
test -f "$root/usr/lib/sharpite-demo/obsolete.txt"
test -f "$root/usr/share/pixmaps/sharpite-demo.png"
test "$(readlink "$root/usr/bin/sharpite-demo")" = '../lib/sharpite-demo/Sharpite.Demo'
grep -Fx 'Exec=/usr/bin/sharpite-demo %U' "$root/usr/share/applications/sharpite-demo.desktop"
grep -Fx 'MimeType=text/plain;application/vnd.sharpite.demo;x-scheme-handler/sharpite-demo;' "$root/usr/share/applications/sharpite-demo.desktop"
grep -F '<glob pattern="*.spdoc"' "$root/usr/share/mime/packages/sharpite-demo.xml"

unlink "$fixture/publish input/obsolete.txt"
ln -s Sharpite.Demo "$fixture/publish input/link"
if "$@" bundle rpm --input "$fixture/publish input" --manifest "$fixture/upgrade.json" --output "$fixture/upgrade.rpm" > "$fixture/link.log" 2>&1; then
  echo 'Expected the publish tree link to be rejected.' >&2
  exit 1
fi
grep -q 'Refusing package input link' "$fixture/link.log"
test ! -e "$fixture/upgrade.rpm"
unlink "$fixture/publish input/link"

"$@" bundle rpm --input "$fixture/publish input" --manifest "$fixture/upgrade.json" --output "$fixture/upgrade.rpm"
manage_package -U --nodeps "$fixture/upgrade.rpm"
test "$(manage_package -q --qf '%{VERSION}-%{RELEASE}' sharpite-demo)" = '1.0.0-2'
test ! -e "$root/usr/lib/sharpite-demo/obsolete.txt"
cmp "$root/usr/lib/sharpite-demo/Sharpite.Demo" "$published/Sharpite.Demo"
cmp "$fixture/publish input/help.txt" "$root/usr/lib/sharpite-demo/help.txt"
export XDG_DATA_HOME="$fixture/profile/data" XDG_CONFIG_HOME="$fixture/profile/config" XDG_CACHE_HOME="$fixture/profile/cache"
export DOTNET_BUNDLE_EXTRACT_BASE_DIR="$fixture/profile/dotnet"
if ! timeout -k 5s 90s "$root/usr/bin/sharpite-demo" --smoke --no-tray \
    --test-packaged-activation 'sharpite-demo://open/package' > "$fixture/launch.log" 2>&1; then
  cat "$fixture/launch.log" >&2
  exit 1
fi
grep -Fx 'OK: packaged app resource directory and resolution' "$fixture/launch.log"
grep '^PASS: ' "$fixture/launch.log"

. "$repo/eng/test-linux-file-association.sh"
check_file_association "$root" "$fixture"

manage_package -e sharpite-demo
test ! -e "$root/usr/lib/sharpite-demo"
test ! -L "$root/usr/bin/sharpite-demo"
test ! -e "$root/usr/share/applications/sharpite-demo.desktop"
test ! -e "$root/usr/share/mime/packages/sharpite-demo.xml"
if manage_package -q sharpite-demo; then exit 1; fi
echo "PASS: RPM install, launch, upgrade and removal evidence at $fixture"
