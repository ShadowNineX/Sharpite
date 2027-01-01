#!/bin/sh
# Run from verify-ci.sh with its disposable runner and isolated Flatpak user installation.
set -eu
if [ "${GITHUB_ACTIONS:-}" != true ] || [ "${SHARPITE_CI_RUNNER:-}" != github-hosted ] || [ "${RUNNER_OS:-}" != Linux ]; then
  echo 'This test is restricted to disposable GitHub-hosted runners.' >&2
  exit 1
fi
[ "$#" -eq 3 ] || { echo 'Usage: verify-portal-ci.sh PUBLISH_DIRECTORY INSTALLATION_WORK_DIRECTORY ARCH' >&2; exit 2; }
root=$(CDPATH= cd -- "$(dirname -- "$0")/../.." && pwd)
publish=$(CDPATH= cd -- "$1" && pwd)
parent=$(CDPATH= cd -- "$2" && pwd)
arch=$3
case "$parent" in "$root"/artifacts/flatpak-ci.*) ;; *) echo 'Expected the isolated Flatpak work directory.' >&2; exit 1 ;; esac
[ "${XDG_DATA_HOME:-}" = "$parent/user-data" ] && [ "${XDG_CONFIG_HOME:-}" = "$parent/user-config" ] ||
  { echo 'Expected the private Flatpak installation.' >&2; exit 1; }
: "${DISPLAY:?private Xvfb display required}" "${RUNNER_TEMP:?runner temporary directory required}"
if [ ! -c /dev/fuse ] || [ ! -r /dev/fuse ] || [ ! -w /dev/fuse ]; then
  echo 'The unprivileged document portal requires an accessible /dev/fuse.' >&2
  exit 1
fi
uid=$(id -u)
documents_runtime="/run/user/$uid"
# Flatpak binds the portal at this canonical path inside the sandbox. The host portal
# emits literal mountpoint URIs, so give only the document daemon this runtime path.
if [ ! -e "$documents_runtime" ] && [ ! -L "$documents_runtime" ]; then
  sudo -n install -d -o "$uid" -g "$(id -g)" -m 0700 "$documents_runtime"
fi
if [ ! -d "$documents_runtime" ] || [ -L "$documents_runtime" ] ||
  [ "$(stat -c '%u:%a' "$documents_runtime")" != "$uid:700" ] ||
  [ -e "$documents_runtime/doc" ] || [ -L "$documents_runtime/doc" ]; then
  echo 'Expected an owned canonical runner runtime directory without an existing document portal.' >&2
  exit 1
fi
id=org.sharpite.PortalPickerCi
if flatpak info --user "$id" >/dev/null 2>&1; then
  echo 'Refusing to replace an installed picker probe.' >&2
  exit 1
fi
work="$parent/portal"
mkdir "$work"
portal_logs() {
  if [ -f "$work/gtk.log" ]; then
    printf '\nFlatpak portal GTK titles and keyboard focus\n'
    grep -E 'set_title\(|wl_keyboard[@#][0-9]+\.(enter|leave)\(' "$work/gtk.log" | tail -24
    printf '\nFlatpak portal GTK chooser shortcut and Return keys\n'
    grep -E 'wl_keyboard[@#][0-9]+\.key\([^)]*, (1|28|29|38|46|56), [01]\)' "$work/gtk.log" | tail -80
  fi
  if [ -f "$work/bus.log" ]; then
    printf '\nFlatpak portal D-Bus response statuses\n'
    grep -A 1 'interface=org.freedesktop.portal.Request; member=Response' "$work/bus.log" | tail -24
  fi
  for log in weston-stderr.log weston.log gtk.log portal.log documents.log bus.log app.log; do
    if [ -f "$work/$log" ]; then
      printf '\nFlatpak portal log %s\n' "$log"
      tail -80 "$work/$log"
    fi
  done
}
echo 'Flatpak portal stage: build and install the picker fixture'
cat > "$work/app.desktop" <<EOF
[Desktop Entry]
Type=Application
Name=Sharpite portal qualification
Exec=$id
Icon=$id
Terminal=false
Categories=Development;
EOF
cat > "$work/app.metainfo.xml" <<EOF
<component type="desktop-application">
  <id>$id</id><name>Sharpite portal qualification</name><summary>Test the managed file chooser</summary>
  <metadata_license>CC0-1.0</metadata_license><project_license>MIT</project_license>
  <launchable type="desktop-id">$id.desktop</launchable>
  <description><p>Tests user-selected documents in a sandbox.</p></description>
</component>
EOF
desktop-file-validate "$work/app.desktop"
pwsh -NoProfile -File "$root/eng/flatpak/stage.ps1" -Publish "$publish" -Id "$id" -Entry PortalPickerProbe \
  -Arch "$arch" -Desktop "$work/app.desktop" -Metainfo "$work/app.metainfo.xml" \
  -Icon "$root/src/Sharpite.Build/sharpite.png" -Output "$work/stage"
cd "$work/stage"
timeout 600 flatpak-builder --disable-download --arch="$arch" --state-dir="$work/state" --repo="$work/repo" \
  "$work/build" "$id.json"
flatpak build-bundle --arch="$arch" "$work/repo" "$work/portal.flatpak" "$id"
timeout 180 flatpak install --user --app --noninteractive --assumeyes --no-related --bundle "$work/portal.flatpak"
app_ref=$(flatpak info --user --arch="$arch" --show-ref "$id")
flatpak info --user --show-permissions "$app_ref" > "$work/permissions.ini"
if grep -Eq '^filesystems=|^shared=.*network|^\[(System Bus Policy|Session Bus Policy)\]' "$work/permissions.ini"; then
  echo 'Unexpected filesystem, network or D-Bus grants for the portal probe.' >&2
  exit 1
fi

export XDG_STATE_HOME="$work/user-state"
mkdir "$work/host-files" "$XDG_CONFIG_HOME/xdg-desktop-portal" "$XDG_STATE_HOME"
printf '%s' 'Sharpite restricted portal payload' > "$work/host-files/selected.txt"
printf '%s' 'Sharpite unselected decoy' > "$work/host-files/decoy.txt"
printf '%s\n' '[preferred]' 'default=gtk' > "$XDG_CONFIG_HOME/xdg-desktop-portal/portals.conf"
# Keep the Wayland and FUSE socket paths within the UNIX socket limit.
XDG_RUNTIME_DIR=$(mktemp -d "$RUNNER_TEMP/sharpite-portal.XXXXXXXX")
export XDG_RUNTIME_DIR WAYLAND_DISPLAY=sharpite-portal XDG_CURRENT_DESKTOP=SharpiteCi XDG_SESSION_TYPE=wayland
unset WAYLAND_SOCKET GDK_BACKEND
printf '%s\n' '[core]' 'backend=x11' 'renderer=pixman' 'xwayland=false' > "$work/weston.ini"
echo 'Flatpak portal stage: start nested Weston and wait for its Wayland socket'
weston --config="$work/weston.ini" --socket="$WAYLAND_DISPLAY" --idle-time=0 \
  --width=1120 --height=770 --log="$work/weston.log" > "$work/weston-stderr.log" 2>&1 &
compositor=$!
trap 'kill "$compositor" 2>/dev/null || true; wait "$compositor" 2>/dev/null || true' EXIT
for attempt in $(seq 1 100); do
  [ ! -S "$XDG_RUNTIME_DIR/$WAYLAND_DISPLAY" ] || break
  kill -0 "$compositor" 2>/dev/null || break
  sleep 0.1
done
if [ ! -S "$XDG_RUNTIME_DIR/$WAYLAND_DISPLAY" ]; then
  echo 'Nested Weston exited or did not open its Wayland socket.' >&2
  portal_logs
  exit 1
fi
echo 'Flatpak portal stage: focus the single nested Weston X11 output'
# Weston sets an EWMH title and a WM_CLASS. xdotool --name reads the legacy WM_NAME.
if ! xwindow=$(timeout 10 xdotool search --sync --onlyvisible --maxdepth 1 --class '^Weston Compositor$'); then
  echo 'Timed out or failed finding the mapped Weston X11 output by class.' >&2
  portal_logs
  exit 1
fi
case "$xwindow" in
  ''|*[!0-9]*) echo 'Expected exactly one mapped Weston X11 output.' >&2; portal_logs; exit 1 ;;
esac
if ! timeout 10 xdotool windowfocus --sync "$xwindow" ||
  [ "$(timeout 10 xdotool getwindowfocus -f)" != "$xwindow" ]; then
  echo 'Could not verify X11 keyboard focus on the nested Weston output.' >&2
  portal_logs
  exit 1
fi

if ! dbus-run-session -- sh -s "$root" "$work" "$app_ref" "$documents_runtime" <<'SESSION'
set -eu
root=$1
work=$2
app_ref=$3
documents_runtime=$4
app='' monitor='' backend='' portal='' documents=''
cleanup() {
  for process in "$app" "$monitor" "$backend" "$portal" "$documents"; do
    [ -z "$process" ] || { kill "$process" 2>/dev/null || true; wait "$process" 2>/dev/null || true; }
  done
}
trap cleanup EXIT
echo 'Flatpak portal stage: start the Wayland GTK portal backend'
env -u DISPLAY -u XAUTHORITY LC_ALL=C GDK_BACKEND=wayland WAYLAND_DEBUG=client GSETTINGS_BACKEND=memory NO_AT_BRIDGE=1 \
  /usr/libexec/xdg-desktop-portal-gtk > "$work/gtk.log" 2>&1 &
backend=$!
gdbus wait --session --timeout 15 org.freedesktop.impl.portal.desktop.gtk
echo 'Flatpak portal stage: start the document portal and verify its mount'
env XDG_RUNTIME_DIR="$documents_runtime" /usr/libexec/xdg-document-portal > "$work/documents.log" 2>&1 &
documents=$!
gdbus wait --session --timeout 15 org.freedesktop.portal.Documents
gdbus call --session --timeout 15 --dest org.freedesktop.portal.Documents \
  --object-path /org/freedesktop/portal/documents --method org.freedesktop.portal.Documents.GetMountPoint
mountpoint -q "$documents_runtime/doc"
echo 'Flatpak portal stage: start the desktop portal and launch the confined picker'
/usr/libexec/xdg-desktop-portal --verbose > "$work/portal.log" 2>&1 &
portal=$!
gdbus wait --session --timeout 15 org.freedesktop.portal.Desktop

dbus-monitor --session "type='method_call',interface='org.freedesktop.portal.FileChooser',member='OpenFile'" \
  "type='method_call',interface='org.freedesktop.impl.portal.FileChooser',member='OpenFile'" \
  "type='signal',interface='org.freedesktop.portal.Request',member='Response'" > "$work/bus.log" 2>&1 &
monitor=$!
env -u DISPLAY -u XAUTHORITY timeout --kill-after=5 110 flatpak run --user \
  --env=GDK_BACKEND=wayland --env=SHARPITE_TRACE=1 --env=SHARPITE_CI_PORTAL_PICKER=1 \
  "$app_ref" "$work/host-files/selected.txt" "$work/host-files/decoy.txt" > "$work/app.log" 2>&1 &
app=$!

focused_picker_surface() {
  awk -v title="$1" '
    function object(kind) {
      if (match($0, kind "[@#][0-9]+")) return substr($0, RSTART + length(kind) + 1, RLENGTH - length(kind) - 1)
      return ""
    }
    /xdg_wm_base[@#][0-9]+\.get_xdg_surface\(/ {
      surface = object("wl_surface")
      surfaces[object("xdg_surface")] = surface
      # The mapping line distinguishes later reuse of the same Wayland object ID.
      mappings[surface] = NR
    }
    /xdg_surface[@#][0-9]+\.get_toplevel\(/ { toplevels[object("xdg_toplevel")] = surfaces[object("xdg_surface")] }
    /xdg_toplevel[@#][0-9]+\.set_title\(/ {
      surface = toplevels[object("xdg_toplevel")]
      if (index($0, "set_title(\"" title "\")")) picker = surface
      else if (picker == surface) picker = ""
    }
    /wl_keyboard[@#][0-9]+\.enter\(/ { focused = object("wl_surface") }
    /wl_keyboard[@#][0-9]+\.leave\(/ { focused = "" }
    /wl_surface[@#][0-9]+\.destroy\(/ {
      surface = object("wl_surface")
      if (picker == surface) picker = ""
      if (focused == surface) focused = ""
    }
    END { if (picker != "" && picker == focused) print picker ":" mappings[picker]; else exit 1 }
  ' "$work/gtk.log"
}
wait_for_picker_focus() {
  printf 'Flatpak portal stage: wait for keyboard focus on "%s"\n' "$1"
  for attempt in $(seq 1 200); do
    if picker_focus=$(focused_picker_surface "$1"); then
      printf 'Flatpak portal stage: "%s" has keyboard focus on Wayland surface %s\n' "$1" "${picker_focus%:*}"
      return 0
    fi
    if ! kill -0 "$app" 2>/dev/null; then break; fi
    sleep 0.1
  done
  echo "Timed out waiting for the Wayland portal chooser to receive keyboard focus ($1)." >&2
  return 1
}
submit_picker_location() {
  previous_lines=$(wc -l < "$work/gtk.log")
  xdotool key Return
  for attempt in $(seq 1 50); do
    # Wayland sends Linux evdev keycode 28 for Return and state 0 for release.
    if awk -v previous="$previous_lines" 'NR > previous && /wl_keyboard[@#][0-9]+\.key\([^)]*, 28, 0\)/ { received = 1 }
      END { exit !received }' "$work/gtk.log"; then
      return 0
    fi
    if ! kill -0 "$app" 2>/dev/null; then return 0; fi
    sleep 0.1
  done
  echo 'The GTK portal did not receive the Return key release.' >&2
  return 1
}
wait_for_picker_focus 'Sharpite portal cancel'
# Use the GTK Cancel button mnemonic. Escape closes the dialog with response 2.
xdotool key alt+c
wait_for_picker_focus 'Sharpite portal choose'
choose_focus=$picker_focus
xdotool key ctrl+l
xdotool type --clearmodifiers "$work/host-files/selected.txt"
submit_picker_location
# GTK entry completion can consume the first Return. Allow the picker to close,
# and retransmit once only if the exact chooser still holds keyboard focus.
still_focused=1
for attempt in $(seq 1 15); do
  if ! kill -0 "$app" 2>/dev/null || [ "$(focused_picker_surface 'Sharpite portal choose')" != "$choose_focus" ]; then
    still_focused=0
    break
  fi
  sleep 0.1
done
if [ "$still_focused" -eq 1 ] && kill -0 "$app" 2>/dev/null &&
  [ "$(focused_picker_surface 'Sharpite portal choose')" = "$choose_focus" ]; then
  echo 'Flatpak portal stage: submit the completed location in the still-focused chooser'
  submit_picker_location
fi
for attempt in $(seq 1 200); do
  kill -0 "$app" 2>/dev/null || break
  sleep 0.1
done
if kill -0 "$app" 2>/dev/null; then
  echo 'The focused GTK file chooser did not complete document selection.' >&2
  exit 1
fi
wait "$app"
app=''
echo 'Flatpak portal stage: verify the chooser responses, filters, and confined document access'
grep -Fx 'Sharpite GTK display: GdkWaylandDisplay' "$work/app.log"
grep -Fx 'PASS: Flatpak managed picker canceled and read only the selected portal document' "$work/app.log"
python3 "$root/eng/flatpak/verify-portal-log.py" "$work/bus.log" "$work/app.log"
SESSION
then
  portal_logs
  exit 1
fi
timeout 180 flatpak uninstall --user --app --noninteractive --assumeyes "$app_ref"
echo "PASS: Flatpak Wayland portal round-trip on $arch; artifacts: $work"
