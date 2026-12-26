#!/bin/sh
set -eu
if [ "$#" -ne 2 ]; then echo 'Usage: stage-code.sh PUBLISH_DIRECTORY NEW_CODE_DIRECTORY' >&2; exit 2; fi
source=$(cd "$1" && pwd -P)
parent=$(cd "$(dirname "$2")" && pwd -P)
dest="$parent/$(basename "$2")"
case "$dest/" in "$source/"*) echo 'Stage outside the publish directory.' >&2; exit 1 ;; esac
test ! -e "$dest" && test ! -L "$dest" || { echo 'Output already exists.' >&2; exit 1; }
# Leave compiler documentation and debug symbols in the original publish. Every
# item copied into Contents/MacOS must be native code for strict verification.
mkdir "$dest"
copied=0
for f in "$source"/* "$source"/.[!.]* "$source"/..?*; do
  if [ -L "$f" ]; then echo "Unexpected symlink in publish: $f" >&2; exit 1; fi
  test -e "$f" || continue
  case "$f" in
    *.dSYM) if [ -d "$f" ]; then continue; fi ;;
    *.pdb) if [ -f "$f" ]; then continue; fi ;;
    *.xml) if [ -f "$f" ] && grep -q '<doc>' "$f" && grep -q '<assembly>' "$f"; then continue; fi ;;
  esac
  if [ ! -f "$f" ] || ! file -b "$f" | grep -q 'Mach-O'; then
    echo "Unexpected publish item: $f. Embed managed code and frontend assets. Package extra resources through the manifest." >&2
    exit 1
  fi
  cp -p "$f" "$dest/"
  copied=1
done
test "$copied" = 1 || { echo 'No Mach-O input.' >&2; exit 1; }
