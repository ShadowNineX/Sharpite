#!/bin/sh
# Verify the Debian bundle in a fresh dpkg root with the host's dependency status.
set -eu
published=${1:?usage: sh eng/test-deb.sh PUBLISHED_DIRECTORY CLI_COMMAND [CLI_ARGUMENTS...]}
shift
if [ "$#" -eq 0 ]; then
  echo 'Pass the sharpite executable or dotnet followed by the path to Sharpite.Cli.dll.' >&2
  exit 2
fi

repo=$(CDPATH= cd -- "$(dirname -- "$0")/.." && pwd)
fixture=$(mktemp -d "${TMPDIR:-/tmp}/sharpite-deb-test.XXXXXX")
root="$fixture/install"
mkdir -p "$fixture/publish input" "$root/var/lib/dpkg" "$fixture/profile/data" "$fixture/profile/cache" "$fixture/profile/config"
cp -a "$published/." "$fixture/publish input/"
# Resolve dependencies against installed host versions while confining package state to the fixture.
awk 'BEGIN { RS=""; ORS="\n\n" } !/^Package: sharpite-demo\n/' /var/lib/dpkg/status > "$root/var/lib/dpkg/status"
cp "$repo/src/Sharpite.Build/sharpite.png" "$fixture/icon.png"
manifest="$repo/samples/Sharpite.Demo/packaging/linux/deb.json"
sed 's|\.\./\.\./\.\./\.\./src/Sharpite.Build/sharpite.png|icon.png|' "$manifest" > "$fixture/deb.json"
sed 's/"version": "1.0.0"/"version": "1.0.1"/' "$fixture/deb.json" > "$fixture/upgrade.json"
printf 'Only present in the first package\n' > "$fixture/publish input/obsolete.txt"
printf 'A bundled resource\n' > "$fixture/publish input/help.txt"

first="$fixture/sharpite demo.deb"
"$@" bundle deb --input "$fixture/publish input" --manifest "$fixture/deb.json" --output "$first"
test "$(dpkg-deb --field "$first" Architecture)" = "$(dpkg --print-architecture)"
test "$(dpkg-deb --field "$first" Version)" = '1.0.0'
dpkg-deb --field "$first" Depends | grep -q 'libwebkit2gtk-4.1-0'

"$@" icons "$fixture/icon.png" --output "$fixture/generated" --name sharpite-demo
sed 's|"icon": "icon.png"|"icon": "generated/hicolor"|' "$fixture/deb.json" > "$fixture/hicolor.json"
"$@" bundle deb --input "$fixture/publish input" --manifest "$fixture/hicolor.json" --output "$fixture/hicolor.deb"
dpkg-deb -x "$fixture/hicolor.deb" "$fixture/hicolor-root"
for size in 16 24 32 48 64 128 256 512 1024; do
  cmp "$fixture/generated/hicolor/${size}x${size}/apps/sharpite-demo.png" "$fixture/hicolor-root/usr/share/icons/hicolor/${size}x${size}/apps/sharpite-demo.png"
done
cmp "$fixture/generated/hicolor/256x256/apps/sharpite-demo.png" "$fixture/hicolor-root/usr/share/pixmaps/sharpite-demo.png"
mv "$fixture/generated/hicolor/32x32/apps/sharpite-demo.png" "$fixture/original.png"
ln -s "$fixture/original.png" "$fixture/generated/hicolor/32x32/apps/sharpite-demo.png"
if "$@" bundle deb --input "$fixture/publish input" --manifest "$fixture/hicolor.json" --output "$fixture/link-icon.deb" > "$fixture/icon-link.log" 2>&1; then
  echo 'Expected the hicolor icon link to be rejected.' >&2
  exit 1
fi
grep -q 'Refusing package input link' "$fixture/icon-link.log"
test ! -e "$fixture/link-icon.deb"

if "$@" bundle deb --input "$fixture/publish input" --manifest "$fixture/upgrade.json" --output "$first" > "$fixture/overwrite.log" 2>&1; then
  echo 'Expected the existing package to be preserved.' >&2
  exit 1
fi
grep -q 'Package already exists' "$fixture/overwrite.log"
test "$(dpkg-deb --field "$first" Version)" = '1.0.0'

manage_package() {
  if ! LC_ALL=C dpkg --root="$root" --log="$fixture/dpkg.log" --force-not-root --no-triggers "$@" > "$fixture/transaction.log" 2>&1; then
    tail -n 40 "$fixture/transaction.log" >&2
    return 1
  fi
  # Seeded dependency records have no file lists in the isolated root.
  sed '/missing; assuming package has no files currently installed$/d' "$fixture/transaction.log"
}
manage_package --install "$first"
test -f "$root/usr/lib/sharpite-demo/obsolete.txt"
test -f "$root/usr/share/pixmaps/sharpite-demo.png"
test "$(readlink "$root/usr/bin/sharpite-demo")" = '../lib/sharpite-demo/Sharpite.Demo'
grep -Fx 'Exec=/usr/bin/sharpite-demo %U' "$root/usr/share/applications/sharpite-demo.desktop"
grep -Fx 'MimeType=application/vnd.sharpite.demo;x-scheme-handler/sharpite-demo;' "$root/usr/share/applications/sharpite-demo.desktop"
grep -F '<glob pattern="*.spdoc"' "$root/usr/share/mime/packages/sharpite-demo.xml"

unlink "$fixture/publish input/obsolete.txt"
ln -s Sharpite.Demo "$fixture/publish input/link"
if "$@" bundle deb --input "$fixture/publish input" --manifest "$fixture/upgrade.json" --output "$fixture/upgrade.deb" > "$fixture/link.log" 2>&1; then
  echo 'Expected the publish tree link to be rejected.' >&2
  exit 1
fi
grep -q 'Refusing package input link' "$fixture/link.log"
test ! -e "$fixture/upgrade.deb"
unlink "$fixture/publish input/link"

"$@" bundle deb --input "$fixture/publish input" --manifest "$fixture/upgrade.json" --output "$fixture/upgrade.deb"
manage_package --install "$fixture/upgrade.deb"
test "$(dpkg-query --admindir="$root/var/lib/dpkg" -W -f='${Version}' sharpite-demo)" = '1.0.1'
test ! -e "$root/usr/lib/sharpite-demo/obsolete.txt"
cmp "$fixture/publish input/help.txt" "$root/usr/lib/sharpite-demo/help.txt"
export XDG_DATA_HOME="$fixture/profile/data" XDG_CONFIG_HOME="$fixture/profile/config" XDG_CACHE_HOME="$fixture/profile/cache"
export DOTNET_BUNDLE_EXTRACT_BASE_DIR="$fixture/profile/dotnet"
packaged_url='sharpite-demo://open/package'
# Optional test dependencies: bubblewrap, D-Bus, and PyGObject for the system Python.
# Leave the installed desktop file intact and provide its absolute Exec path only inside the namespace.
check_desktop_registration() {
  phase=$1
  mkdir -p "$fixture/desktop/data" "$fixture/desktop/config"
  cat > "$fixture/record-desktop-launch" <<'EOF'
#!/bin/sh
printf '%s\n' "$#" "$@" > "$SHARPITE_DESKTOP_LAUNCH"
EOF
  chmod 700 "$fixture/record-desktop-launch"
  dbus-run-session -- bwrap --unshare-user --ro-bind / / --dev /dev --bind "$fixture" "$fixture" \
    --tmpfs /usr/bin --ro-bind /usr/bin/sh /usr/bin/sh --ro-bind /usr/bin/python3 /usr/bin/python3 \
    --ro-bind "$fixture/record-desktop-launch" /usr/bin/sharpite-demo \
    --setenv XDG_DATA_HOME "$fixture/desktop/data" --setenv XDG_DATA_DIRS "$root/usr/share" \
    --setenv XDG_CONFIG_HOME "$fixture/desktop/config" --setenv XDG_CONFIG_DIRS "$fixture/desktop/config" \
    --setenv XDG_CURRENT_DESKTOP SharpiteFixture --setenv SHARPITE_DESKTOP_LAUNCH "$fixture/url-launch" \
    -- /usr/bin/python3 -I - "$phase" "$packaged_url" "$root/usr/share/applications" <<'EOF'
import os
from pathlib import Path
import sys
import time

from gi.repository import Gio

phase, url, applications = sys.argv[1:]
desktop_id = "sharpite-demo.desktop"
scheme = "sharpite-demo"
menu = [app for app in Gio.AppInfo.get_all() if app.get_id() == desktop_id and app.should_show()]
if phase == "removed":
    assert not menu, menu
    assert Gio.AppInfo.get_default_for_uri_scheme(scheme) is None
else:
    assert len(menu) == 1, menu
    handler = menu[0]
    assert Path(handler.get_filename()) == Path(applications) / desktop_id
    assert handler.get_display_name() == "Sharpite Demo"
    assert handler.get_executable() == "/usr/bin/sharpite-demo"
    assert handler.supports_uris()
    assert f"x-scheme-handler/{scheme}" in handler.get_supported_types()
    assert handler.set_as_default_for_type(f"x-scheme-handler/{scheme}")
    assert Gio.AppInfo.get_default_for_uri_scheme(scheme).get_id() == desktop_id
    assert Gio.AppInfo.launch_default_for_uri(url, None)
    record = Path(os.environ["SHARPITE_DESKTOP_LAUNCH"])
    deadline = time.monotonic() + 10
    while time.monotonic() < deadline:
        if record.exists() and record.read_text().endswith("\n" + url + "\n"):
            break
        time.sleep(0.02)
    assert record.read_text().splitlines() == ["1", url]
EOF
}
if [ "${SHARPITE_VERIFY_DEB_DESKTOP:-0}" = 1 ]; then
  check_desktop_registration installed
  packaged_url=$(sed -n '2p' "$fixture/url-launch")
  echo 'PASS: GIO discovered the installed menu entry and dispatched the default URL'
fi
if ! timeout -k 5s 90s "$root/usr/bin/sharpite-demo" --smoke --no-tray \
    --test-packaged-activation "$packaged_url" > "$fixture/launch.log" 2>&1; then
  cat "$fixture/launch.log" >&2
  exit 1
fi
grep -Fx 'OK: packaged app resource directory and resolution' "$fixture/launch.log"
grep '^PASS: ' "$fixture/launch.log"

. "$repo/eng/test-linux-file-association.sh"
check_file_association "$root" "$fixture"

manage_package --remove sharpite-demo
test ! -e "$root/usr/lib/sharpite-demo/Sharpite.Demo"
test ! -L "$root/usr/bin/sharpite-demo"
test ! -e "$root/usr/share/applications/sharpite-demo.desktop"
test ! -e "$root/usr/share/mime/packages/sharpite-demo.xml"
if [ "${SHARPITE_VERIFY_DEB_DESKTOP:-0}" = 1 ]; then
  check_desktop_registration removed
  echo 'PASS: GIO no longer resolves the menu entry or default URL after removal'
fi
echo "PASS: Debian install, launch, upgrade and removal evidence at $fixture"
