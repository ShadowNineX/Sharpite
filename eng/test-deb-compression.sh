#!/bin/sh
# Compile and inspect Debian archives with inert ELF headers for both targets.
set -eu
if [ "$#" -eq 0 ]; then
  echo 'Usage: sh eng/test-deb-compression.sh CLI_COMMAND [CLI_ARGUMENTS...]' >&2
  exit 2
fi

work=$(mktemp -d "${TMPDIR:-/tmp}/sharpite-deb-compression.XXXXXXXX")
echo "Debian compression fixture artifacts: $work"
payload="$work/publish"
manifest="$work/manifest.json"
mkdir "$payload"
printf 'Sharpite compression payload\n' > "$payload/help.txt"

mkdir -p "$work/default/DEBIAN"
printf 'Package: sharpite-compression-probe\nVersion: 1.0.0\nArchitecture: all\nMaintainer: Sharpite Test\nDescription: Compression probe\n' > "$work/default/DEBIAN/control"
dpkg-deb --root-owner-group --build "$work/default" "$work/default.deb"
default_members=$(ar t "$work/default.deb")

write_manifest() {
  printf '{"package":"sharpite-compression-probe","version":"1.0.0","name":"Sharpite compression probe","executable":"App","maintainer":"Sharpite Test"%s}\n' "$1" > "$manifest"
}

for arch in amd64 arm64; do
  printf '\177ELF\002\001\001\000\000\000\000\000\000\000\000\000\003\000' > "$payload/App"
  case "$arch" in
    amd64) printf '\076\000' >> "$payload/App" ;;
    arm64) printf '\267\000' >> "$payload/App" ;;
  esac

  for case_name in default gzip gzip-zero xz zstd-default zstd none; do
    case "$case_name" in
      default) config='' ;;
      gzip) config='{"type":"gzip","level":9}'; extension=.gz ;;
      gzip-zero) config='{"type":"gzip","level":0}'; extension='' ;;
      xz) config='{"type":"xz","level":0}'; extension=.xz ;;
      zstd-default) config='{"type":"zstd"}'; extension=.zst ;;
      zstd) config='{"type":"zstd","level":3}'; extension=.zst ;;
      none) config='{"type":"none"}'; extension='' ;;
    esac
    if [ "$case_name" = default ]; then
      write_manifest ''
      expected_members="$default_members"
    else
      write_manifest ",\"compression\":$config"
      expected_members=$(printf 'debian-binary\ncontrol.tar%s\ndata.tar%s\n' "$extension" "$extension")
    fi
    package="$work/$arch-$case_name.deb"
    extracted="$work/$arch-$case_name"
    "$@" bundle deb --input "$payload" --manifest "$manifest" --output "$package"
    test "$(dpkg-deb --field "$package" Architecture)" = "$arch"
    test "$(ar t "$package")" = "$expected_members"
    dpkg-deb --extract "$package" "$extracted"
    installed="$extracted/usr/lib/sharpite-compression-probe"
    cmp "$payload/App" "$installed/App"
    cmp "$payload/help.txt" "$installed/help.txt"
    test -x "$installed/App"
    echo "PASS: $arch $case_name Debian archive members and extracted bytes"
  done
done

for rejection in algorithm gzip-level xz-level zstd-level negative-level none-level missing-type; do
  case "$rejection" in
    algorithm) config='{"type":"bzip2"}'; diagnostic='Set compression.type to' ;;
    gzip-level) config='{"type":"gzip","level":10}'; diagnostic='Set compression.level between 0 and 9 for gzip' ;;
    xz-level) config='{"type":"xz","level":10}'; diagnostic='Set compression.level between 0 and 9 for xz' ;;
    zstd-level) config='{"type":"zstd","level":23}'; diagnostic='Set compression.level between 0 and 22 for zstd' ;;
    negative-level) config='{"type":"zstd","level":-1}'; diagnostic='Set compression.level between 0 and 22 for zstd' ;;
    none-level) config='{"type":"none","level":0}'; diagnostic='Omit compression.level' ;;
    missing-type) config='{"level":3}'; diagnostic='type' ;;
  esac
  write_manifest ",\"compression\":$config"
  output="$work/invalid-$rejection.deb"
  if "$@" bundle deb --input "$payload" --manifest "$manifest" --output "$output" > "$work/invalid-$rejection.log" 2>&1; then
    echo "Expected Debian compression setting $rejection to fail." >&2
    exit 1
  fi
  grep -Fq "$diagnostic" "$work/invalid-$rejection.log"
  test ! -e "$output"
done
echo 'PASS: unsupported Debian compression settings produced diagnostics and no archives'
