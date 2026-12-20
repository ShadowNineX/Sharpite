#!/bin/sh
set -eu

device=${1:?usage: sh eng/test-ios-simulator.sh BOOTED_SIMULATOR_UDID}
root=$(CDPATH= cd -- "$(dirname -- "$0")/.." && pwd)
case $(uname -m) in
  arm64) rid=iossimulator-arm64 ;;
  x86_64) rid=iossimulator-x64 ;;
  *) printf 'Unsupported iOS simulator host architecture.\n' >&2; exit 1 ;;
esac
mkdir -p "$root/artifacts"
probe=$(mktemp -d "$root/artifacts/ios-simulator.XXXXXX")
output="$probe/build"
app_id=org.sharpite.iosdemo
log="$probe/console.log"

dotnet build "$root/samples/Sharpite.iOSDemo/Sharpite.iOSDemo.csproj" -c Release -r "$rid" -o "$output"
app="$output/Sharpite.iOSDemo.app"
test -d "$app"
xcrun simctl install "$device" "$app"
xcrun simctl launch --terminate-running-process --console "$device" "$app_id" --sharpite-smoke >"$log" 2>&1 &
launcher=$!
trap 'xcrun simctl terminate "$device" "$app_id" >/dev/null 2>&1 || true; wait "$launcher" || true' EXIT
for _ in $(seq 1 60); do
  if grep -Fq 'PASS: iOS WebView reached C#' "$log"; then
    printf 'PASS: iOS WebView reached C#\n'
    exit 0
  fi
  if grep -Fq 'FAIL: Unexpected iOS greeting' "$log" || ! kill -0 "$launcher" 2>/dev/null; then
    break
  fi
  sleep 1
done
cat "$log" >&2
exit 1
