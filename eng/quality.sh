#!/usr/bin/env bash
set -euo pipefail
cd "$(dirname "$0")/.."
version=0.4.1
binary="sonda-$version-x86_64-linux"
checksum=d5d0978f22c14492a5d180fa1c10c623c9af44fece80d33782fb587a6a27c2bd
out=artifacts/sonda
mkdir -p "$out"
if [[ ! -f $out/$binary ]]; then
  curl --fail --location --retry 3 --proto '=https' --proto-redir '=https' \
    "https://github.com/lvaoliveira/sonda/releases/download/v$version/$binary" -o "$out/$binary"
fi
echo "$checksum  $out/$binary" | sha256sum --check
chmod +x "$out/$binary"
status=0
"$out/$binary" scan . --new-code none --format json --output "$out/report.json" || status=$?
jq -r '.issues[] | select(.category != "code_smell") | "\(.path):\(.line) \(.rule) \(.message)"' "$out/report.json"
jq '.gate' "$out/report.json"
exit "$status"
