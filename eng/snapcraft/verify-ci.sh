#!/bin/sh
# This changes the host: use only on an ephemeral GitHub-hosted Ubuntu runner.
set -eu
if [ "$#" -ne 1 ]; then
  echo "Usage: $0 PUBLISHED_DEMO_DIRECTORY" >&2
  exit 2
fi
if [ "${GITHUB_ACTIONS:-}" != true ] || [ "${SHARPITE_CI_RUNNER:-}" != github-hosted ] ||
   [ "${RUNNER_OS:-}" != Linux ]; then
  echo 'Refusing to install or build outside a disposable GitHub-hosted Linux runner.' >&2
  exit 1
fi
if [ ! -r /etc/os-release ]; then echo 'Missing host OS information.' >&2; exit 1; fi
. /etc/os-release
if [ "$ID" != ubuntu ] || [ "$VERSION_ID" != 24.04 ]; then
  echo 'The core24 host build requires Ubuntu 24.04.' >&2
  exit 1
fi
if systemd-detect-virt --container >/dev/null 2>&1; then
  echo 'Snap confinement requires a VM, not a container job.' >&2
  exit 1
fi
case "$(uname -m)" in x86_64) arch=amd64;; aarch64) arch=arm64;; *) echo 'Unsupported runner architecture.' >&2; exit 1;; esac
if [ -z "${DISPLAY:-}" ] || [ -z "${DBUS_SESSION_BUS_ADDRESS:-}" ]; then
  echo 'Run under dbus-run-session -- xvfb-run -a with a graphical session.' >&2
  exit 1
fi
for tool in snap pwsh sudo timeout awk df systemctl systemd-run desktop-file-validate; do
  command -v "$tool" >/dev/null 2>&1 || { echo "Missing required tool: $tool" >&2; exit 1; }
done
sudo -n true
root=$(CDPATH= cd -- "$(dirname -- "$0")/../.." && pwd)
publish=$(CDPATH= cd -- "$1" && pwd)
[ -f "$publish/Sharpite.Demo" ] || { echo 'Missing published Sharpite.Demo.' >&2; exit 1; }
free_kb=$(df -Pk "$root" | awk 'NR == 2 { print $4 }')
[ "$free_kb" -ge 8388608 ] || { echo 'At least 8 GiB of workspace disk space is required.' >&2; exit 1; }
name=sharpite-ci-probe
desktop="/var/lib/snapd/desktop/applications/${name}_${name}.desktop"
launcher="/snap/bin/$name"
echo 'Waiting for snapd to finish seeding the disposable runner'
timeout 300 sudo -n snap wait system seed.loaded
if snap list "$name" >/dev/null 2>&1; then
  echo "Refusing to replace installed snap $name." >&2
  exit 1
fi
for path in "$desktop" "$launcher" "/var/snap/$name" "$HOME/snap/$name" "$HOME/.snap/data/$name" \
  "/root/snap/$name" "/root/.snap/data/$name"; do
  if sudo -n test -e "$path" || sudo -n test -L "$path"; then
    echo "Refusing to reuse existing Snap fixture path $path." >&2
    exit 1
  fi
done
echo "Staging the $arch snap"
project=$(pwsh -NoProfile -File "$root/eng/snapcraft/New-SnapcraftProject.ps1" \
  -Publish "$publish" -Executable Sharpite.Demo -Name "$name" -Version 0.0.1 \
  -Title 'Sharpite CI Probe' -Icon "$root/src/Sharpite.Build/sharpite.png")
[ -f "$project/snapcraft.yaml" ] || { echo 'Snapcraft project generation failed.' >&2; exit 1; }
grep -Fx "  $arch:" "$project/snapcraft.yaml" >/dev/null || { echo 'Publish and runner architectures do not match.' >&2; exit 1; }
grep -Fx 'confinement: strict' "$project/snapcraft.yaml" >/dev/null || { echo 'Expected strict confinement.' >&2; exit 1; }

# Snapcraft uses classic confinement; the application remains strictly confined.
if ! snap list snapcraft >/dev/null 2>&1; then
  timeout 600 sudo -n snap install snapcraft --classic
fi
cd "$project"
# Snapcraft installs build prerequisites into this disposable Ubuntu runner.
timeout 1800 sudo -n env DEBIAN_FRONTEND=noninteractive /snap/bin/snapcraft pack --destructive-mode
set -- ./*.snap
[ "$#" -eq 1 ] && [ -f "$1" ] || { echo 'Expected exactly one newly built snap.' >&2; exit 1; }
timeout 600 sudo -n snap install --dangerous "$1"
snap info --verbose "$name" > package-info.log
cat package-info.log
grep -Eq '^[[:space:]]*confinement:[[:space:]]+strict[[:space:]]*$' package-info.log
snap connections "$name"
test -x "$launcher"
desktop-file-validate "$desktop"
grep -Fx "X-SnapInstanceName=$name" "$desktop"
grep -Eq "^Exec=(.*[[:space:]])?$launcher\$" "$desktop"
echo 'PASS: Snap installed launcher and desktop export'

# Snapd needs the user's systemd manager to create the confined process scope.
# The temporary D-Bus session used by the build has no user manager of its own.
uid=$(id -u)
sudo -n systemctl start "user@$uid.service"
export XDG_RUNTIME_DIR="/run/user/$uid"
export DBUS_SESSION_BUS_ADDRESS="unix:path=$XDG_RUNTIME_DIR/bus"
systemctl --user start dbus.socket
test -S "$XDG_RUNTIME_DIR/bus"
for attempt in launch relaunch; do
  log="$attempt.log"
  status=0
  timeout --signal=TERM --kill-after=5 120 systemd-run --user --wait --pipe --collect \
    --property=RuntimeMaxSec=90 --setenv=DISPLAY --setenv=XAUTHORITY --setenv=XDG_RUNTIME_DIR \
    --setenv=DBUS_SESSION_BUS_ADDRESS --setenv=GDK_BACKEND --setenv=LIBGL_ALWAYS_SOFTWARE \
    --setenv=WEBKIT_DISABLE_DMABUF_RENDERER /usr/bin/snap run "$name" --smoke --no-tray > "$log" 2>&1 || status=$?
  cat "$log"
  if [ "$status" -ne 0 ]; then
    echo "Confined snap $attempt failed with status $status." >&2
    exit 1
  fi
  grep -Fxq 'PASS: native webview, generated C# call, broadcast and typed frontend request' "$log" || {
    echo "The installed app did not complete its native webview $attempt smoke test." >&2; exit 1;
  }
  echo "PASS: Strict Snap $attempt"
done

timeout 300 sudo -n snap remove --purge "$name"
if snap list "$name" >/dev/null 2>&1 || [ -e "$desktop" ] || [ -L "$desktop" ] ||
  [ -e "$launcher" ] || [ -L "$launcher" ]; then
  echo 'Snap application, launcher or desktop export remains after removal.' >&2
  exit 1
fi
echo 'PASS: Snap application, launcher and desktop export removed'
echo "PASS: built, installed and launched strict Snapcraft package on $arch"
