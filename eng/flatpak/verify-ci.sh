#!/bin/sh
# Disposable GitHub-hosted CI runners only; installs runtimes into an isolated user data directory.
set -eu
if [ "${GITHUB_ACTIONS:-}" != true ] || [ "${SHARPITE_CI_RUNNER:-}" != github-hosted ] || [ "${RUNNER_OS:-}" != Linux ]; then
  echo 'This test is restricted to disposable GitHub-hosted runners.' >&2
  exit 1
fi
if [ "$#" -lt 1 ] || [ "$#" -gt 2 ]; then
  echo 'Usage: verify-ci.sh PUBLISH_DIRECTORY [PORTAL_PROBE_DIRECTORY]' >&2
  exit 2
fi
root=$(CDPATH= cd -- "$(dirname -- "$0")/../.." && pwd)
publish=$(CDPATH= cd -- "$1" && pwd)
portal_probe=
if [ "$#" -eq 2 ]; then portal_probe=$(CDPATH= cd -- "$2" && pwd); fi
test -f "$publish/Sharpite.Demo" || { echo 'Missing Sharpite.Demo executable.' >&2; exit 1; }
case "$(uname -m)" in x86_64) arch=x86_64 ;; aarch64) arch=aarch64 ;; *) echo 'Unsupported architecture.' >&2; exit 1 ;; esac
mkdir -p "$root/artifacts"
work=$(mktemp -d "$root/artifacts/flatpak-ci.XXXXXXXX")
export XDG_DATA_HOME="$work/user-data" XDG_CONFIG_HOME="$work/user-config" XDG_CACHE_HOME="$work/user-cache"
mkdir -p "$XDG_DATA_HOME" "$XDG_CONFIG_HOME" "$XDG_CACHE_HOME"
id=org.sharpite.FlatpakSmoke
cat > "$work/app.desktop" <<EOF
[Desktop Entry]
Type=Application
Name=Sharpite Flatpak Smoke
Exec=$id
Icon=$id
Terminal=false
Categories=Development;
EOF
cat > "$work/app.metainfo.xml" <<EOF
<component type="desktop-application">
  <id>$id</id><name>Sharpite Flatpak Smoke</name><summary>Test the Sharpite desktop runtime</summary>
  <metadata_license>CC0-1.0</metadata_license><project_license>MIT</project_license>
  <launchable type="desktop-id">$id.desktop</launchable>
  <description><p>Tests the packaged desktop runtime in a sandbox.</p></description>
</component>
EOF
desktop-file-validate "$work/app.desktop"
pwsh -NoProfile -File "$root/eng/flatpak/stage.ps1" -Publish "$publish" -Id "$id" -Entry Sharpite.Demo \
  -Arch "$arch" -Desktop "$work/app.desktop" -Metainfo "$work/app.metainfo.xml" \
  -Icon "$root/src/Sharpite.Build/sharpite.png" -Output "$work/stage"
flatpak remote-add --user --if-not-exists flathub https://dl.flathub.org/repo/flathub.flatpakrepo
timeout 1200 flatpak install --user --noninteractive --assumeyes --arch="$arch" flathub \
  org.gnome.Platform//51 org.gnome.Sdk//51
cd "$work/stage"
timeout 600 flatpak-builder --disable-download --arch="$arch" --state-dir="$work/state" --repo="$work/repo" \
  "$work/build" "$id.json"
flatpak build-bundle --arch="$arch" "$work/repo" "$work/smoke.flatpak" "$id"
timeout 180 flatpak install --user --noninteractive --assumeyes --no-related --bundle "$work/smoke.flatpak"
app_ref=$(flatpak info --user --arch="$arch" --show-ref "$id")
location=$(flatpak info --user --show-location "$app_ref")
desktop="$XDG_DATA_HOME/flatpak/exports/share/applications/$id.desktop"
test -x "$location/files/bin/$id"
desktop-file-validate "$desktop"
grep -Fx "X-Flatpak=$id" "$desktop"
grep -Fx "Exec=$(command -v flatpak) run --branch=${app_ref##*/} --arch=$arch --command=$id $id" "$desktop"
echo 'PASS: Flatpak installed launcher and desktop export'

flatpak info --user --show-permissions "$app_ref" > "$work/permissions.ini"
cat "$work/permissions.ini"
grep -Fxq 'shared=ipc;' "$work/permissions.ini"
grep -Fxq 'devices=dri;' "$work/permissions.ini"
# Flatpak may serialize x11 as a compatibility alias when fallback-x11 is set.
# fallback-x11 takes precedence on supported Flatpak versions.
socket_permissions=$(sed -n 's/^sockets=//p' "$work/permissions.ini" |
  tr ';' '\n' | sed '/^$/d' | LC_ALL=C sort | paste -sd ';' -)
case "$socket_permissions" in
  'fallback-x11;wayland'|'fallback-x11;wayland;x11') ;;
  *) echo "Unexpected socket permissions in Flatpak deployment: $socket_permissions" >&2; exit 1 ;;
esac
if grep -Eq '^filesystems=|^\[(System Bus Policy|Session Bus Policy)\]' "$work/permissions.ini"; then
  echo 'Unexpected filesystem or D-Bus permissions in Flatpak deployment.' >&2
  exit 1
fi
echo 'PASS: Flatpak installed sandbox metadata'

for attempt in launch relaunch; do
  log="$work/$attempt.log"
  if ! timeout 120 flatpak run --user --env=GDK_BACKEND=x11 --env=LIBGL_ALWAYS_SOFTWARE=1 \
      --env=WEBKIT_DISABLE_DMABUF_RENDERER=1 "$app_ref" --smoke --no-tray > "$log" 2>&1; then
    cat "$log"
    echo "Flatpak $attempt failed or timed out." >&2
    exit 1
  fi
  cat "$log"
  grep -Fq 'PASS: native webview, generated C# call, broadcast and typed frontend request' "$log" || {
    echo "Flatpak $attempt smoke marker missing." >&2; exit 1;
  }
  echo "PASS: Flatpak confined app $attempt"
done

timeout 180 flatpak uninstall --user --app --noninteractive --assumeyes "$app_ref"
if flatpak info --user "$app_ref" >/dev/null 2>&1 || [ -e "$desktop" ] || [ -L "$desktop" ]; then
  echo 'Flatpak application or desktop export remains after removal.' >&2
  exit 1
fi
echo 'PASS: Flatpak application and desktop export removed'
echo "Flatpak installed-app smoke passed; artifacts: $work"
if [ -n "$portal_probe" ]; then
  sh "$root/eng/flatpak/verify-portal-ci.sh" "$portal_probe" "$work" "$arch"
fi
