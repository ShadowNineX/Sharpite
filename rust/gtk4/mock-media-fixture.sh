#!/usr/bin/env bash
# Qualify the private GTK4 media handler without a host display, audio or devices.
set -euo pipefail

unavailable() {
    printf 'UNAVAILABLE: %s\n' "$*" >&2
    exit 2
}

if (( $# < 2 || $# > 3 )); then
    unavailable "Usage: $0 <lifecycle-probe> <private GTK4 lifecycle library> [all|x11|wayland]"
fi

case ${3:-all} in
    all) modes=(x11 wayland) ;;
    x11) modes=(x11) ;;
    wayland) modes=(wayland) ;;
    *) unavailable "Mode must be all, x11, or wayland." ;;
esac

for tool in realpath readlink timeout grep; do
    type -P "$tool" >/dev/null || unavailable "The launcher requires $tool."
done

probe=$(realpath -e -- "$1") || unavailable "The compiled lifecycle-probe is missing."
library=$(realpath -e -- "$2") || unavailable "The private GTK4 library is missing."
[[ -f $probe && -x $probe && ${probe##*/} == lifecycle-probe ]] ||
    unavailable "Supply the compiled private lifecycle-probe executable."
[[ -f $library && ${library##*/} == libsharpite_gtk4_lifecycle.so ]] ||
    unavailable "Supply the private libsharpite_gtk4_lifecycle.so."

bubblewrap=${SHARPITE_GTK4_BWRAP:-$(type -P bwrap || true)}
[[ $bubblewrap == /* && -f $bubblewrap && -x $bubblewrap ]] ||
    unavailable "An absolute Bubblewrap executable is required."
bubblewrap=$(realpath -e -- "$bubblewrap") || unavailable "Bubblewrap could not be resolved."
host_network=$(readlink /proc/self/ns/net) || unavailable "The caller's network namespace is unavailable."

for path in "$probe" "$library"; do
    case $path in
        /usr/*|/etc/*|/proc/*|/dev/*|/run/*) unavailable "Build both fixture files outside system directories." ;;
    esac
done

# Preserve Ubuntu's runtime symlinks. The probe stays at its exact absolute
# path so a temporary, caller-provisioned AppArmor attachment can match it.
runtime=(--ro-bind /usr /usr --ro-bind /etc /etc)
for directory in /bin /sbin /lib /lib32 /lib64; do
    if [[ -L $directory ]]; then
        runtime+=(--symlink "$(readlink -- "$directory")" "$directory")
    elif [[ -d $directory ]]; then
        runtime+=(--ro-bind "$directory" "$directory")
    fi
done

run_isolated() {
    # WebKit's child sandbox binds these sysfs paths. Empty directories keep
    # host hardware metadata out of the fixture.
    timeout -k 5s 45s "$bubblewrap" \
        --unshare-user --unshare-net --unshare-pid --unshare-ipc --unshare-uts \
        --die-with-parent --new-session --clearenv --setenv PATH /usr/bin:/bin \
        "${runtime[@]}" --proc /proc --dev /dev --tmpfs /tmp --tmpfs /run \
        --dir /sys/block --dir /sys/bus --dir /sys/class --dir /sys/dev --dir /sys/devices \
        --ro-bind "$probe" "$probe" --ro-bind "$library" "$library" --chdir /tmp \
        /usr/bin/bash --noprofile --norc -s -- "$probe" "$library" "$1" "$host_network" <<'SANDBOX'
set -euo pipefail
probe=$1 library=$2 mode=$3 host_network=$4

missing() {
    printf 'UNAVAILABLE: %s\n' "$*" >&2
    exit 2
}

sandbox_network=$(readlink /proc/self/ns/net) || missing "The test network namespace is unavailable."
[[ -n $sandbox_network && $sandbox_network != "$host_network" && -c /dev/null &&
   ! -e /dev/snd && ! -e /dev/dri && ! -e /run/user && ! -e /run/dbus &&
   ! -e /mnt/wslg ]] || missing "Bubblewrap did not provide the required private namespace."
if compgen -G '/dev/video*' >/dev/null || compgen -G '/dev/media*' >/dev/null; then
    missing "A camera device is visible inside the test namespace."
fi

tools=(dbus-run-session dbus-daemon timeout)
if [[ $mode == x11 ]]; then
    tools+=(xvfb-run Xvfb xauth openbox xprop)
else
    tools+=(weston)
fi
for tool in "${tools[@]}"; do
    type -P "$tool" >/dev/null || missing "$mode fixture requires $tool."
done

umask 077
workspace=$(mktemp -d /tmp/sharpite-gtk4-mock-media.XXXXXXXX)
export HOME="$workspace/home" TMPDIR="$workspace/tmp" XDG_RUNTIME_DIR="$workspace/runtime"
export XDG_DATA_HOME="$workspace/data" XDG_CACHE_HOME="$workspace/cache"
export XDG_CONFIG_HOME="$workspace/config" XDG_STATE_HOME="$workspace/state"
mkdir -m 700 "$HOME" "$TMPDIR" "$XDG_RUNTIME_DIR" "$XDG_DATA_HOME" "$XDG_CACHE_HOME" "$XDG_CONFIG_HOME" "$XDG_STATE_HOME"
export LANG=C.UTF-8 GDK_BACKEND="$mode" XDG_SESSION_TYPE="$mode"
export GSETTINGS_BACKEND=memory NO_AT_BRIDGE=1 GTK_A11Y=none
export LIBGL_ALWAYS_SOFTWARE=1 WEBKIT_DISABLE_DMABUF_RENDERER=1 SHARPITE_TRACE=1
export SHARPITE_GTK4_TEST_MOCK_MEDIA=1 SHARPITE_GTK4_TEST_PROFILE_ROOT="$workspace"
printf 'READY: private mock-media isolation\n'

if [[ $mode == x11 ]]; then
    xvfb-run -a --server-args='-screen 0 1280x900x24 -noreset -nolisten tcp' \
        dbus-run-session -- bash --noprofile --norc -s -- "$probe" "$library" <<'X11'
set -euo pipefail
openbox --sm-disable >"$XDG_RUNTIME_DIR/openbox.log" 2>&1 &
wm=$!
trap 'kill "$wm" 2>/dev/null || true; wait "$wm" 2>/dev/null || true' EXIT
ready() {
    xprop -root _NET_SUPPORTING_WM_CHECK | grep -Eq 'window id # 0x[1-9a-f][0-9a-f]*'
}
for attempt in {1..50}; do
    ready && break
    kill -0 "$wm" 2>/dev/null || break
    sleep .1
done
if ! ready; then
    cat "$XDG_RUNTIME_DIR/openbox.log" >&2
    echo 'UNAVAILABLE: private X11 window manager did not become ready.' >&2
    exit 2
fi
echo 'READY: private x11 display'
timeout -k 5s 30s "$1" "$2" --mock-media
X11
else
    export WAYLAND_DISPLAY=sharpite-mock-media
    dbus-run-session -- bash --noprofile --norc -s -- "$probe" "$library" <<'WAYLAND'
set -euo pipefail
printf '%s\n' '[core]' 'backend=headless' 'renderer=pixman' 'xwayland=false' >"$XDG_RUNTIME_DIR/weston.ini"
weston --config="$XDG_RUNTIME_DIR/weston.ini" --socket="$WAYLAND_DISPLAY" --idle-time=0 \
    >"$XDG_RUNTIME_DIR/weston.log" 2>&1 &
compositor=$!
trap 'kill "$compositor" 2>/dev/null || true; wait "$compositor" 2>/dev/null || true' EXIT
for attempt in {1..50}; do
    [[ -S $XDG_RUNTIME_DIR/$WAYLAND_DISPLAY ]] && break
    kill -0 "$compositor" 2>/dev/null || break
    sleep .1
done
if [[ ! -S $XDG_RUNTIME_DIR/$WAYLAND_DISPLAY ]]; then
    cat "$XDG_RUNTIME_DIR/weston.log" >&2
    echo 'UNAVAILABLE: private Weston compositor did not become ready.' >&2
    exit 2
fi
echo 'READY: private wayland display'
if ! timeout -k 5s 30s "$1" "$2" --mock-media; then
    cat "$XDG_RUNTIME_DIR/weston.log" >&2
    exit 1
fi
WAYLAND
fi
SANDBOX
}

for mode in "${modes[@]}"; do
    status=0
    result=$(run_isolated "$mode" 2>&1) || status=$?
    printf '%s\n' "$result"
    if grep -q '^UNAVAILABLE:' <<<"$result"; then
        exit 2
    fi
    if ! grep -Fxq 'READY: private mock-media isolation' <<<"$result"; then
        unavailable "$mode did not enter the fixture namespace. Check Bubblewrap and Ubuntu's scoped user namespace policy."
    fi
    if ! grep -Fxq "READY: private $mode display" <<<"$result"; then
        unavailable "$mode could not start a private display."
    fi
    if (( status != 0 )); then
        printf 'FAIL: private %s mock-media probe exited with status %d.\n' "$mode" "$status" >&2
        exit 1
    fi

    backend=GdkX11Display
    [[ $mode == wayland ]] && backend=GdkWaylandDisplay
    for marker in \
        "Sharpite GTK 4 display: $backend" \
        'PASS: GTK4 mock camera allow, microphone deny, combined deny and WebKit default denial used scoped profile and document callbacks' \
        'PASS: GTK4 trusted local media policy rejected remote windows/navigation and blocked the child page from loading' \
        'PASS: GTK4 reentrant fragment navigation, same-URI reload and accepted close did not authorize stale mock capture'; do
        if [[ $(grep -Fxc "$marker" <<<"$result" || true) != 1 ]]; then
            printf 'FAIL: private %s mock-media probe did not report exactly one %s\n' "$mode" "$marker" >&2
            exit 1
        fi
    done
    printf 'PASS: private %s mock-media fixture verified all native checks.\n' "$mode"
done
