#!/bin/sh
# Build and install only on a disposable Linux desktop VM with snapd and Snapcraft.
set -eu
if [ "$#" -ne 4 ] || [ "$1" != '--install-in-disposable-vm' ]; then
  echo "Usage: $0 --install-in-disposable-vm PROJECT SNAP_NAME READY_MARKER" >&2
  exit 2
fi
project=$2
name=$3
marker=$4
case "$name" in ''|*[!a-z0-9-]*|-*|*-) echo 'Invalid snap name' >&2; exit 2;; esac
[ -n "$marker" ] || { echo 'A nonempty application readiness marker is required.' >&2; exit 2; }
[ -f "$project/snapcraft.yaml" ] || { echo 'Missing snapcraft.yaml.' >&2; exit 2; }
grep -Fx "name: $name" "$project/snapcraft.yaml" >/dev/null || { echo 'Snap name does not match the project.' >&2; exit 2; }
installed=$(snap list)
if printf '%s\n' "$installed" | awk -v name="$name" 'NR > 1 && $1 == name { found=1 } END { exit !found }'; then
  echo "Refusing to replace installed snap $name." >&2
  exit 1
fi
cd "$project"
# Refuse ambiguous packages or an old output; use a fresh generated project.
if find . -maxdepth 1 -name '*.snap' -print -quit | grep -q .; then
  echo 'The project already contains a snap. Generate a fresh project.' >&2
  exit 1
fi
snapcraft pack
set -- ./*.snap
[ "$#" -eq 1 ] && [ -f "$1" ] || { echo 'Expected exactly one built snap.' >&2; exit 1; }
sudo -n snap install --dangerous "$1"
# A purpose-built probe must print READY_MARKER after its webview renders.
# Timeout terminates the snap command; the VM remains disposable and installed.
set +e
timeout --signal=TERM --kill-after=5 45 snap run "$name" > launch.log 2>&1
status=$?
set -e
cat launch.log
if [ "$status" -ne 0 ] && [ "$status" -ne 124 ]; then
  echo "Snap launch failed with status $status." >&2
  exit 1
fi
grep -F -- "$marker" launch.log >/dev/null || { echo 'The app did not report webview readiness.' >&2; exit 1; }
echo 'PASS: built, installed and launched the confined desktop snap'
