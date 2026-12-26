#!/bin/sh
# Disposable GitHub-hosted CI runners only; installs runtimes into an isolated user data directory.
set -eu
if [ "${GITHUB_ACTIONS:-}" != true ] || [ "${SHARPITE_CI_RUNNER:-}" != github-hosted ] || [ "${RUNNER_OS:-}" != Linux ]; then
  echo 'This test is restricted to disposable GitHub-hosted runners.' >&2
  exit 1
fi
if [ "$#" -ne 1 ]; then echo 'Usage: verify-ci.sh PUBLISH_DIRECTORY' >&2; exit 2; fi
root=$(CDPATH= cd -- "$(dirname -- "$0")/../.." && pwd)
publish=$(CDPATH= cd -- "$1" && pwd)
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
timeout 120 flatpak run --user --arch="$arch" --env=GDK_BACKEND=x11 --env=LIBGL_ALWAYS_SOFTWARE=1 \
  --env=WEBKIT_DISABLE_DMABUF_RENDERER=1 "$id" --smoke --no-tray > "$work/smoke.log" 2>&1 || {
    cat "$work/smoke.log"; echo 'Flatpak launch failed or timed out.' >&2; exit 1;
  }
cat "$work/smoke.log"
grep -F 'PASS: native webview, generated C# call, broadcast and typed frontend request' "$work/smoke.log" >/dev/null || {
  echo 'Flatpak smoke marker missing.' >&2; exit 1;
}
echo "Flatpak installed-app smoke passed; artifacts: $work"
