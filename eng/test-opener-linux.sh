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
mkdir -p "$fixture/bin" "$fixture/data/applications" "$fixture/config" "$fixture/named"
cat > "$fixture/bin/sharpite-opener-handler" <<'EOF'
#!/bin/sh
set -eu
printf '%s\n' "$#" "$@" >> "$SHARPITE_OPENER_MARKER"
EOF
chmod +x "$fixture/bin/sharpite-opener-handler"
cat > "$fixture/bin/sharpite-opener-url-handler" <<'EOF'
#!/bin/sh
set -eu
printf '%s\n' "$#" "$@" >> "$SHARPITE_OPENER_URL_MARKER"
EOF
chmod +x "$fixture/bin/sharpite-opener-url-handler"
cat > "$fixture/bin/sharpite-opener-named-handler" <<'EOF'
#!/bin/sh
set -eu
printf '%s\t%s\n' "$#" "${1-}" >> "$SHARPITE_OPENER_NAMED_MARKER"
EOF
chmod +x "$fixture/bin/sharpite-opener-named-handler"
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
cat > "$fixture/named/sharpite-opener-selected-fixture.desktop" <<'EOF'
[Desktop Entry]
Type=Application
Name=Sharpite Test Selected Handler
Exec=sharpite-opener-named-handler %u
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
  export SHARPITE_OPENER_NAMED_MARKER="$fixture/opened-named"
  export SHARPITE_OPENER_NAMED_DESKTOP="$fixture/named/sharpite-opener-selected-fixture.desktop"
  export SHARPITE_OPENER_EXPECTED_URL="sharpite-opener-test://hand-off/allowed/read%20me?literal=a%2Bb%25&order=two#section"
  assert_associations() {
    LC_ALL=C gio mime text/plain | sed -n "1p" | grep -q ": sharpite-opener-fixture\.desktop$"
    for scheme in sharpite-opener-test sharpite-opener-other; do
      LC_ALL=C gio mime "x-scheme-handler/$scheme" | sed -n "1p" |
        grep -q ": sharpite-opener-url-fixture\.desktop$"
    done
  }
  wait_records() {
    attempt=0
    until test -s "$1" && test "$(wc -l < "$1")" -ge "$2"; do
      attempt=$((attempt + 1))
      if test "$attempt" -ge 60; then
        printf "Missing opener records in %s\n" "$1" >&2
        exit 1
      fi
      sleep 0.05
    done
  }
  assert_associations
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
  wait_records "$SHARPITE_OPENER_MARKER" 2
  wait_records "$SHARPITE_OPENER_URL_MARKER" 2
  wait_records "$SHARPITE_OPENER_NAMED_MARKER" 2
  printf "1\n%s\n" "$first" > "$fixture/expected-default-path"
  printf "1\n%s\n" "$SHARPITE_OPENER_EXPECTED_URL" > "$fixture/expected-default-url"
  printf "1\t%s\n" "$first" "$SHARPITE_OPENER_EXPECTED_URL" | LC_ALL=C sort > "$fixture/expected-named"
  LC_ALL=C sort "$SHARPITE_OPENER_NAMED_MARKER" > "$fixture/actual-named"
  cmp "$fixture/expected-default-path" "$SHARPITE_OPENER_MARKER"
  cmp "$fixture/expected-default-url" "$SHARPITE_OPENER_URL_MARKER"
  cmp "$fixture/expected-named" "$fixture/actual-named"
  assert_associations
  echo "OK: GIO received exactly one granted URI with its original escapes, query and fragment"
  echo "OK: GIO passed the literal file path and FileManager1 received the exact two item URIs"
  echo "OK: the selected desktop entry received the exact file and URI arguments and the default associations stayed intact"
' sharpite-opener-test "$fixture" "$first" "$second" "$app" "$@"
