#!/bin/sh
# Compile and inspect Debian archives with inert ELF headers for both targets.
set -eu
if [ "$#" -eq 0 ]; then
  echo 'Usage: sh eng/test-deb-compression.sh CLI_COMMAND [CLI_ARGUMENTS...]' >&2
  exit 2
fi
case_names='default gzip gzip-zero xz zstd-default zstd none'
if [ "${SHARPITE_DEB_TEST_EXTRA_COMPRESSION:-0}" = 1 ]; then
  for tool in bzip2 zstd; do
    command -v "$tool" >/dev/null || { echo "Missing optional tool $tool." >&2; exit 1; }
  done
  case_names="$case_names bzip2 bzip2-default zstd-fast zstd-fast-minimum"
fi
export SOURCE_DATE_EPOCH=1700000000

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

  for case_name in $case_names; do
    control_extension=''
    data_extension=''
    case "$case_name" in
      default) config='' ;;
      gzip) config='{"type":"gzip","level":9}'; control_extension=.gz; data_extension=.gz ;;
      gzip-zero) config='{"type":"gzip","level":0}' ;;
      xz) config='{"type":"xz","level":0}'; control_extension=.xz; data_extension=.xz ;;
      zstd-default) config='{"type":"zstd"}'; control_extension=.zst; data_extension=.zst ;;
      zstd) config='{"type":"zstd","level":3}'; control_extension=.zst; data_extension=.zst ;;
      none) config='{"type":"none"}' ;;
      bzip2) config='{"type":"bzip2","level":1}'; control_extension=.gz; data_extension=.bz2 ;;
      bzip2-default) config='{"type":"bzip2"}'; control_extension=.gz; data_extension=.bz2 ;;
      zstd-fast) config='{"type":"zstd","level":-5}'; control_extension=.zst; data_extension=.zst ;;
      zstd-fast-minimum) config='{"type":"zstd","level":-131072}'; control_extension=.zst; data_extension=.zst ;;
    esac
    if [ "$case_name" = default ]; then
      write_manifest ''
      expected_members="$default_members"
    else
      write_manifest ",\"compression\":$config"
      expected_members=$(printf 'debian-binary\ncontrol.tar%s\ndata.tar%s\n' "$control_extension" "$data_extension")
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
    case "$case_name" in
      none)
        ar p "$package" control.tar > "$work/$arch-control.tar"
        ar p "$package" data.tar > "$work/$arch-data.tar" ;;
      bzip2*|zstd-fast*)
        dpkg-deb --ctrl-tarfile "$package" > "$work/$arch-$case_name-control.tar"
        dpkg-deb --fsys-tarfile "$package" > "$work/$arch-$case_name-data.tar"
        cmp "$work/$arch-control.tar" "$work/$arch-$case_name-control.tar"
        cmp "$work/$arch-data.tar" "$work/$arch-$case_name-data.tar" ;;
    esac
    case "$case_name" in
      bzip2) test "$(ar p "$package" data.tar.bz2 | head -c 4)" = BZh1 ;;
      bzip2-default) test "$(ar p "$package" data.tar.bz2 | head -c 4)" = BZh9 ;;
      zstd-fast*)
        fast=5
        if [ "$case_name" = zstd-fast-minimum ]; then fast=131072; fi
        zstd -q --fast="$fast" -c "$work/$arch-data.tar" > "$work/$arch-expected.zst"
        ar p "$package" data.tar.zst > "$work/$arch-actual.zst"
        cmp "$work/$arch-expected.zst" "$work/$arch-actual.zst" ;;
    esac
    echo "PASS: $arch $case_name Debian archive members and extracted bytes"
  done
done

for rejection in algorithm gzip-level xz-level zstd-level zstd-minimum bzip2-level none-level missing-type; do
  case "$rejection" in
    algorithm) config='{"type":"brotli"}'; diagnostic='Set compression.type to' ;;
    gzip-level) config='{"type":"gzip","level":10}'; diagnostic='Set compression.level between 0 and 9 for gzip' ;;
    xz-level) config='{"type":"xz","level":10}'; diagnostic='Set compression.level between 0 and 9 for xz' ;;
    zstd-level) config='{"type":"zstd","level":23}'; diagnostic='Set compression.level between -131072 and 22 for zstd' ;;
    zstd-minimum) config='{"type":"zstd","level":-131073}'; diagnostic='Set compression.level between -131072 and 22 for zstd' ;;
    bzip2-level) config='{"type":"bzip2","level":0}'; diagnostic='Set compression.level between 1 and 9 for bzip2' ;;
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
