#!/bin/sh
# Compile and inspect RPMs for the host architecture without installing them.
set -eu
if [ "$#" -eq 0 ]; then
  echo 'Usage: sh eng/test-rpm-compression.sh CLI_COMMAND [CLI_ARGUMENTS...]' >&2
  exit 2
fi

work=$(mktemp -d "${TMPDIR:-/tmp}/sharpite-rpm-compression.XXXXXXXX")
echo "RPM compression fixture artifacts: $work"
payload="$work/publish"
manifest="$work/manifest.json"
mkdir "$payload"
printf 'Sharpite compression payload\n' > "$payload/help.txt"
printf '\177ELF\002\001\001\000\000\000\000\000\000\000\000\000\003\000' > "$payload/App"
arch=$(uname -m)
case "$arch" in
  x86_64) printf '\076\000' >> "$payload/App" ;;
  aarch64) printf '\267\000' >> "$payload/App" ;;
  *) echo "Unsupported RPM fixture architecture: $arch" >&2; exit 2 ;;
esac

write_manifest() {
  printf '{"package":"sharpite-compression-probe","version":"1.0.0","name":"Sharpite compression probe","executable":"App","license":"MIT"%s}\n' "$1" > "$manifest"
}

for case_name in default gzip gzip-zero gzip-default xz zstd zstd-maximum bzip2 none; do
  case "$case_name" in
    default) config='' ;;
    gzip) config='{"type":"gzip","level":9}'; algorithm=gzip; level=9 ;;
    gzip-zero) config='{"type":"gzip","level":0}'; algorithm=gzip; level=0 ;;
    gzip-default) config='{"type":"gzip"}'; algorithm=gzip; level='' ;;
    xz) config='{"type":"xz","level":0}'; algorithm=xz; level=0 ;;
    zstd) config='{"type":"zstd","level":3}'; algorithm=zstd; level=3 ;;
    zstd-maximum) config='{"type":"zstd","level":22}'; algorithm=zstd; level=22 ;;
    bzip2) config='{"type":"bzip2","level":1}'; algorithm=bzip2; level=1 ;;
    none) config='{"type":"none"}'; algorithm=none; level='' ;;
  esac
  if [ "$case_name" = default ]; then
    write_manifest ''
  else
    write_manifest ",\"compression\":$config"
  fi
  package="$work/$case_name.rpm"
  archive="$work/$case_name.tar"
  "$@" bundle rpm --input "$payload" --manifest "$manifest" --output "$package"
  test "$(rpm -qp --qf '%{ARCH}:%{PAYLOADFORMAT}' "$package")" = "$arch:cpio"
  if [ "$case_name" = none ]; then
    case "$(rpm -qp --qf '%{PAYLOADCOMPRESSOR}' "$package")" in
      '(none)'|none) ;;
      *) echo 'Expected an uncompressed RPM payload.' >&2; exit 1 ;;
    esac
  elif [ "$case_name" != default ]; then
    test "$(rpm -qp --qf '%{PAYLOADCOMPRESSOR}:%{PAYLOADFLAGS}' "$package")" = "$algorithm:$level"
  fi
  rpm --checksig "$package"
  rpm2archive --nocompression - < "$package" > "$archive"
  for file in App help.txt; do
    tar -xOf "$archive" "./usr/lib/sharpite-compression-probe/$file" > "$work/extracted"
    cmp "$payload/$file" "$work/extracted"
  done
  echo "PASS: $arch $case_name RPM payload headers, digest and extracted bytes"
done

for rejection in algorithm gzip-level xz-level zstd-level negative-level bzip2-level none-level missing-type; do
  case "$rejection" in
    algorithm) config='{"type":"brotli"}'; diagnostic='Set compression.type to' ;;
    gzip-level) config='{"type":"gzip","level":10}'; diagnostic='Set compression.level between 0 and 9 for gzip' ;;
    xz-level) config='{"type":"xz","level":10}'; diagnostic='Set compression.level between 0 and 9 for xz' ;;
    zstd-level) config='{"type":"zstd","level":23}'; diagnostic='Set compression.level between 0 and 22 for zstd' ;;
    negative-level) config='{"type":"zstd","level":-5}'; diagnostic='RPM toolchain does not support negative Zstandard levels' ;;
    bzip2-level) config='{"type":"bzip2","level":0}'; diagnostic='Set compression.level between 1 and 9 for bzip2' ;;
    none-level) config='{"type":"none","level":0}'; diagnostic='Omit compression.level' ;;
    missing-type) config='{"level":3}'; diagnostic='type' ;;
  esac
  write_manifest ",\"compression\":$config"
  output="$work/invalid-$rejection.rpm"
  if "$@" bundle rpm --input "$payload" --manifest "$manifest" --output "$output" > "$work/invalid-$rejection.log" 2>&1; then
    echo "Expected RPM compression setting $rejection to fail." >&2
    exit 1
  fi
  grep -Fq "$diagnostic" "$work/invalid-$rejection.log"
  test ! -e "$output"
done
echo 'PASS: unsupported RPM compression settings produced diagnostics and no archives'
