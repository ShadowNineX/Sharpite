#!/usr/bin/env bash
# Qualify the clipboard without connecting to a preexisting graphical session.
set -euo pipefail

if (( $# < 1 || $# > 2 )); then
    printf 'Usage: %s <private GTK4 lifecycle library> [all|x11|wayland|seatless]\n' "$0" >&2
    exit 2
fi

fixture=$(CDPATH= cd -- "$(dirname -- "$0")" && pwd)
library=$(realpath -e -- "$1")
if [[ ! -f $library || ${library##*/} != libsharpite_gtk4_lifecycle.so ]]; then
    echo 'Supply the private libsharpite_gtk4_lifecycle.so built from rust/gtk4.' >&2
    exit 2
fi

require_tools() {
    local tool
    for tool in "$@"; do
        if ! type -P "$tool" >/dev/null; then
            printf 'Install the clipboard fixture prerequisite %s and rerun.\n' "$tool" >&2
            exit 2
        fi
    done
}

require_tools python3 dbus-run-session dbus-daemon dbus-update-activation-environment timeout
case ${2:-all} in
    all) modes=(x11 wayland seatless); require_tools Xvfb openbox xprop weston ;;
    x11) modes=(x11); require_tools Xvfb openbox xprop ;;
    wayland) modes=(wayland); require_tools Xvfb weston ;;
    seatless) modes=(seatless); require_tools weston ;;
    *) echo 'Mode must be all, x11, wayland, or seatless.' >&2; exit 2 ;;
esac
python3 -I -S -B - "${modes[@]}" <<'PY'
import ctypes
import sys

modes = sys.argv[1:]
libraries = ("libgtk-3.so.0", "libX11.so.6") if set(modes) - {"seatless"} else ()
if "wayland" in modes:
    libraries += ("libXtst.so.6",)
for library in libraries:
    try:
        ctypes.CDLL(library)
    except OSError as error:
        raise SystemExit(f"Install the clipboard fixture prerequisite {library}: {error}")
PY

umask 077
workspace=$(mktemp -d /tmp/sharpite-gtk4-clipboard.XXXXXXXX)
trap 'find -P "$workspace" -xdev -depth -delete' EXIT
trap 'exit 130' INT
trap 'exit 143' TERM

for mode in "${modes[@]}"; do
    (
        profile="$workspace/$mode"
        export HOME="$profile/home" XDG_RUNTIME_DIR="$profile/runtime" XDG_CONFIG_HOME="$profile/config"
        export XDG_CACHE_HOME="$profile/cache" XDG_DATA_HOME="$profile/data" XDG_STATE_HOME="$profile/state"
        mkdir -p "$HOME" "$XDG_RUNTIME_DIR" "$XDG_CONFIG_HOME" "$XDG_CACHE_HOME" "$XDG_DATA_HOME" "$XDG_STATE_HOME"
        unset DISPLAY XAUTHORITY WAYLAND_DISPLAY WAYLAND_SOCKET DBUS_SESSION_BUS_ADDRESS
        unset DBUS_STARTER_ADDRESS DBUS_STARTER_BUS_TYPE AT_SPI_BUS_ADDRESS GDK_BACKEND XDG_SESSION_TYPE
        unset SHARPITE_GTK4_CLIPBOARD_XVFB_SEAT SHARPITE_GTK4_CLIPBOARD_XVFB_DISPLAY
        unset SHARPITE_GTK4_CLIPBOARD_XVFB_PID SHARPITE_GTK4_CLIPBOARD_XVFB_AUTHORITY
        export SHARPITE_GTK4_PRIVATE_CLIPBOARD=1 GSETTINGS_BACKEND=memory NO_AT_BRIDGE=1
        export LIBGL_ALWAYS_SOFTWARE=1 WEBKIT_DISABLE_DMABUF_RENDERER=1
        dbus-run-session -- bash -s -- "$mode" "$library" "$fixture/clipboard_probe.py" "$profile" <<'SESSION'
set -euo pipefail
mode=$1 library=$2 probe=$3 profile=$4
xvfb= openbox_pid= compositor=

stop_child() {
    local pid=$1 tick
    [[ -n $pid ]] || return 0
    if owned_child "$pid"; then
        kill "$pid" 2>/dev/null || true
        for tick in {1..20}; do
            owned_child "$pid" || break
            sleep .05
        done
        if owned_child "$pid"; then kill -KILL "$pid" 2>/dev/null || true; fi
    fi
    wait "$pid" 2>/dev/null || true
}

owned_child() {
    local pid=$1
    [[ -r /proc/$pid/status ]] && grep -Eq "^PPid:[[:space:]]+$BASHPID$" "/proc/$pid/status" 2>/dev/null
}

cleanup() {
    local status=$?
    stop_child "$openbox_pid"
    stop_child "$compositor"
    stop_child "$xvfb"
    if (( status != 0 )); then
        for log in "$profile"/*.log; do
            if [[ -f $log ]]; then tail -n 40 "$log" >&2; fi
        done
    fi
}
trap cleanup EXIT
trap 'exit 130' INT
trap 'exit 143' TERM

start_xvfb() {
    local attempt tick lock_file
    for attempt in {1..5}; do
        authority="$profile/Xauthority-$attempt"
        # The existing probe checks the server argv and cookie display number.
        # Choose a fresh display before preparing its Xauthority record.
        number=$(python3 -I -S -B - "$authority" <<'PY'
import os
from pathlib import Path
import secrets
import struct
import sys

for _ in range(32):
    number = str(100 + secrets.randbelow(24000))
    if not Path(f"/tmp/.X{number}-lock").exists() and not Path(f"/tmp/.X11-unix/X{number}").exists():
        break
else:
    raise SystemExit("Failed to choose an unused X11 display")

fields = (os.fsencode(os.uname().nodename), number.encode(), b"MIT-MAGIC-COOKIE-1", os.urandom(16))
with os.fdopen(os.open(sys.argv[1], os.O_CREAT | os.O_EXCL | os.O_WRONLY, 0o600), "wb") as stream:
    stream.write(struct.pack(">H", 256))
    for field in fields:
        stream.write(struct.pack(">H", len(field)))
        stream.write(field)
print(number)
PY
        )
        display=":$number"
        lock_file="/tmp/.X$number-lock"
        Xvfb "$display" -screen 0 1280x900x24 -noreset -nolisten tcp -auth "$authority" \
            >"$profile/xvfb-$attempt.log" 2>&1 &
        xvfb=$!
        for tick in {1..50}; do
            if ! kill -0 "$xvfb" 2>/dev/null; then break; fi
            if [[ -S /tmp/.X11-unix/X$number && -f $lock_file && $(<"$lock_file") =~ ^[[:space:]]*$xvfb$ ]]; then
                return
            fi
            sleep .1
        done
        stop_child "$xvfb"
        xvfb=
    done
    echo 'Could not reserve a private Xvfb display.' >&2
    return 1
}

if [[ $mode != seatless ]]; then
    start_xvfb
    python3 -I -S -B - "$display" "$xvfb" "$authority" <<'PY'
import ctypes
import os
import socket
import struct
import sys

display, pid, authority = sys.argv[1:]
path = os.fsencode(f"/tmp/.X11-unix/X{display[1:]}")
credential_size = struct.calcsize("3i")
with socket.socket(socket.AF_UNIX) as endpoint:
    endpoint.connect(path)
    peer_pid, peer_uid, _ = struct.unpack("3i", endpoint.getsockopt(socket.SOL_SOCKET, socket.SO_PEERCRED, credential_size))
if peer_pid != int(pid) or peer_uid != os.getuid():
    raise SystemExit("The selected socket does not belong to the launcher-owned Xvfb")
x11 = ctypes.CDLL("libX11.so.6")
x11.XOpenDisplay.argtypes = [ctypes.c_char_p]
x11.XOpenDisplay.restype = ctypes.c_void_p
x11.XConnectionNumber.argtypes = [ctypes.c_void_p]
x11.XConnectionNumber.restype = ctypes.c_int
x11.XCloseDisplay.argtypes = [ctypes.c_void_p]
os.environ["XAUTHORITY"] = os.path.join(os.environ["HOME"], "missing-authority")
if x11.XOpenDisplay(display.encode()):
    raise SystemExit("Private Xvfb unexpectedly accepted a connection without its cookie")
os.environ["XAUTHORITY"] = authority
connection = x11.XOpenDisplay(display.encode())
if not connection:
    raise SystemExit("The fixture cookie was rejected by Xvfb")
try:
    with socket.socket(fileno=os.dup(x11.XConnectionNumber(connection))) as endpoint:
        peer_pid, peer_uid, _ = struct.unpack("3i", endpoint.getsockopt(socket.SOL_SOCKET, socket.SO_PEERCRED, credential_size))
    if peer_pid != int(pid) or peer_uid != os.getuid():
        raise SystemExit("The authenticated connection does not belong to the launcher-owned Xvfb")
finally:
    x11.XCloseDisplay(connection)
print(f"PASS: launcher-owned private Xvfb {display} required its fresh cookie.")
PY
fi

run_probe() {
    timeout -k 2s 45s python3 -I -S -B "$probe" "$library" "$@"
}

if [[ $mode == x11 ]]; then
    export DISPLAY="$display" XAUTHORITY="$authority" GDK_BACKEND=x11 XDG_SESSION_TYPE=x11
    dbus-update-activation-environment DISPLAY XAUTHORITY GDK_BACKEND XDG_SESSION_TYPE
    openbox --sm-disable >"$profile/openbox.log" 2>&1 &
    openbox_pid=$!
    wm_ready() {
        xprop -root _NET_SUPPORTING_WM_CHECK | grep -Eq 'window id # 0x[1-9a-f][0-9a-f]*'
    }
    for tick in {1..50}; do
        wm_ready && break
        kill -0 "$openbox_pid" 2>/dev/null || break
        sleep .1
    done
    wm_ready || { echo 'Openbox did not become ready.' >&2; exit 1; }
    run_probe
    exit
fi

backend=headless
parent=()
if [[ $mode == wayland ]]; then
    backend=x11
    parent=(DISPLAY="$display" XAUTHORITY="$authority")
fi
export WAYLAND_DISPLAY=sharpite-clipboard GDK_BACKEND=wayland XDG_SESSION_TYPE=wayland
env "${parent[@]}" weston --no-config --backend="$backend" --shell=kiosk --renderer=pixman --idle-time=0 \
    --width=1280 --height=900 --socket="$WAYLAND_DISPLAY" --log="$profile/weston.log" &
compositor=$!
for tick in {1..50}; do
    [[ -S $XDG_RUNTIME_DIR/$WAYLAND_DISPLAY ]] && break
    kill -0 "$compositor" 2>/dev/null || break
    sleep .1
done
[[ -S $XDG_RUNTIME_DIR/$WAYLAND_DISPLAY ]] || { echo 'Weston did not become ready.' >&2; exit 1; }
# Any services started by this private bus use only its private Wayland display.
dbus-update-activation-environment WAYLAND_DISPLAY GDK_BACKEND XDG_SESSION_TYPE
if [[ $mode == seatless ]]; then
    run_probe --seatless
else
    export SHARPITE_GTK4_CLIPBOARD_XVFB_SEAT=1 SHARPITE_GTK4_CLIPBOARD_XVFB_DISPLAY="$display"
    export SHARPITE_GTK4_CLIPBOARD_XVFB_PID="$xvfb" SHARPITE_GTK4_CLIPBOARD_XVFB_AUTHORITY="$authority"
    run_probe
fi
SESSION
    )
done
