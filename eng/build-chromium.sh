#!/bin/sh
set -eu
root=$(CDPATH= cd -- "$(dirname -- "$0")/.." && pwd)
exec pwsh -NoProfile -File "$root/eng/build-chromium.ps1" "$@"
