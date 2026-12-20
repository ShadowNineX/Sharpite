#!/bin/sh
set -eu
app=$(realpath "${1:?usage: test-opener-linux.sh OPENER_PROBE [ARGS...]}")
shift
here=$(CDPATH= cd -- "$(dirname -- "$0")" && pwd)
base=$(dirname -- "$app")
fixture=$(mktemp -d "$base/opener-test.XXXXXX")
public="$base/opener fixture/public"
first="$public/report #100%.txt"
second="$public/readme Å.txt"

cc -std=c11 "$here/../tests/native/file-manager.c" $(pkg-config --cflags --libs gio-2.0) -o "$fixture/file-manager"
mkdir -p "$fixture/bin" "$fixture/data/applications" "$fixture/config"
cat > "$fixture/bin/sharpite-opener-handler" <<'EOF'
#!/bin/sh
set -eu
printf '%s' "$1" > "$SHARPITE_OPENER_MARKER"
EOF
chmod +x "$fixture/bin/sharpite-opener-handler"
cat > "$fixture/data/applications/sharpite-opener-fixture.desktop" <<'EOF'
[Desktop Entry]
Type=Application
Name=Sharpite Test Handler
Exec=sharpite-opener-handler %f
MimeType=text/plain;
NoDisplay=true
EOF
cat > "$fixture/config/mimeapps.list" <<'EOF'
[Default Applications]
text/plain=sharpite-opener-fixture.desktop;
EOF

dbus-run-session -- sh -c '
  set -eu
  fixture=$1
  first=$2
  second=$3
  app=$4
  shift 4
  export PATH="$fixture/bin:$PATH"
  export XDG_DATA_HOME="$fixture/data" XDG_CONFIG_HOME="$fixture/config"
  export SHARPITE_OPENER_MARKER="$fixture/opened"
  "$fixture/file-manager" "$first" "$second" "$fixture/ready" "$fixture/revealed" &
  service=$!
  trap '\''kill "$service" 2>/dev/null || true; wait "$service" 2>/dev/null || true'\'' EXIT
  attempt=0
  until test -f "$fixture/ready"; do
    kill -0 "$service"
    attempt=$((attempt + 1))
    if test "$attempt" -ge 60; then exit 1; fi
    sleep 0.05
  done
  "$app" --file-handler "$@"
  test -f "$fixture/revealed"
  attempt=0
  until test -s "$fixture/opened"; do
    attempt=$((attempt + 1))
    if test "$attempt" -ge 60; then exit 1; fi
    sleep 0.05
  done
  test "$(cat "$fixture/opened")" = "$first"
  echo "OK: GIO passed the literal file path and FileManager1 received the exact two item URIs"
' sharpite-opener-test "$fixture" "$first" "$second" "$app" "$@"
