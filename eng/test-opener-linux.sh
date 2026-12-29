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

sh "$here/../rust/linux-fixture.sh" "$fixture/file-manager"
mkdir -p "$fixture/bin" "$fixture/data/applications" "$fixture/config"
cat > "$fixture/bin/sharpite-opener-handler" <<'EOF'
#!/bin/sh
set -eu
printf '%s' "$1" > "$SHARPITE_OPENER_MARKER"
EOF
chmod +x "$fixture/bin/sharpite-opener-handler"
cat > "$fixture/bin/sharpite-opener-url-handler" <<'EOF'
#!/bin/sh
set -eu
printf '%s\n' "$#" "$@" >> "$SHARPITE_OPENER_URL_MARKER"
EOF
chmod +x "$fixture/bin/sharpite-opener-url-handler"
cat > "$fixture/data/applications/sharpite-opener-fixture.desktop" <<'EOF'
[Desktop Entry]
Type=Application
Name=Sharpite Test Handler
Exec=sharpite-opener-handler %f
MimeType=text/plain;
NoDisplay=true
EOF
cat > "$fixture/data/applications/sharpite-opener-url-fixture.desktop" <<'EOF'
[Desktop Entry]
Type=Application
Name=Sharpite Test URI Handler
Exec=sharpite-opener-url-handler %u
MimeType=x-scheme-handler/sharpite-opener-test;x-scheme-handler/sharpite-opener-other;
NoDisplay=true
EOF
cat > "$fixture/config/mimeapps.list" <<'EOF'
[Default Applications]
text/plain=sharpite-opener-fixture.desktop;
x-scheme-handler/sharpite-opener-test=sharpite-opener-url-fixture.desktop;
x-scheme-handler/sharpite-opener-other=sharpite-opener-url-fixture.desktop;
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
  export SHARPITE_OPENER_URL_MARKER="$fixture/opened-url"
  export SHARPITE_OPENER_EXPECTED_URL="sharpite-opener-test://hand-off/allowed/read%20me?literal=a%2Bb%25&order=two#section"
  for scheme in sharpite-opener-test sharpite-opener-other; do
    LC_ALL=C gio mime "x-scheme-handler/$scheme" | sed -n "1p" |
      grep -q ": sharpite-opener-url-fixture\.desktop$"
  done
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
  attempt=0
  until test -s "$SHARPITE_OPENER_URL_MARKER"; do
    attempt=$((attempt + 1))
    if test "$attempt" -ge 60; then exit 1; fi
    sleep 0.05
  done
  test "$(cat "$SHARPITE_OPENER_URL_MARKER")" = "$(printf "1\n%s" "$SHARPITE_OPENER_EXPECTED_URL")"
  echo "OK: GIO received exactly one granted URI with its original escapes, query and fragment"
  echo "OK: GIO passed the literal file path and FileManager1 received the exact two item URIs"
' sharpite-opener-test "$fixture" "$first" "$second" "$app" "$@"
