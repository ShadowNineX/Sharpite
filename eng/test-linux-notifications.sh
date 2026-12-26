#!/bin/sh
# Use a private session bus. No notification is sent to the desktop session.
set -eu
root=$(CDPATH= cd -- "$(dirname -- "$0")/.." && pwd)
cd "$root"
work=$(mktemp -d "$root/artifacts/notifications.XXXXXXXX")
sh rust/linux-fixture.sh "$work/notification-service"
dotnet build tests/Fixtures/NotificationProbe -c Release -p:UseSharedCompilation=false -v:q
export GDK_BACKEND=x11 GSETTINGS_BACKEND=memory NO_AT_BRIDGE=1
export XDG_CONFIG_HOME="$work/config" XDG_DATA_HOME="$work/data" XDG_CACHE_HOME="$work/cache"
export LIBGL_ALWAYS_SOFTWARE=1 WEBKIT_DISABLE_DMABUF_RENDERER=1
unset AT_SPI_BUS_ADDRESS DBUS_SESSION_BUS_ADDRESS
dbus-run-session -- sh -eu -c '
  export SHARPITE_NOTIFICATION_TEST_BUS="$DBUS_SESSION_BUS_ADDRESS"
  "$1/notification-service" > "$1/service.log" &
  service=$!
  trap "kill $service 2>/dev/null || true; wait $service || true" EXIT
  i=0
  until grep -Fq "Notification service ready" "$1/service.log"; do
    kill -0 "$service"
    i=$((i + 1))
    test "$i" -lt 100
    sleep 0.05
  done
  timeout -k 3s 45s dotnet tests/Fixtures/NotificationProbe/bin/Release/net11.0/NotificationProbe.dll
  grep -F "PASS: server received scheduled notification and close" "$1/service.log"
' sh "$work"
