#!/bin/sh
set -eu

if [ "$#" -ne 1 ]; then
  printf 'Usage: sh eng/test-ios-native-plugin.sh BOOTED_SIMULATOR_UDID\n' >&2
  exit 1
fi
device=$1
root=$(CDPATH= cd -- "$(dirname -- "$0")/.." && pwd)
if [ "$(uname -s)" != Darwin ]; then
  printf 'The Swift plugin smoke test requires macOS and Xcode.\n' >&2
  exit 1
fi
case $(uname -m) in
  arm64) rid=iossimulator-arm64 ;;
  x86_64) rid=iossimulator-x64 ;;
  *) printf 'Unsupported iOS simulator host architecture.\n' >&2; exit 1 ;;
esac
if ! printf '%s\n' "$device" | grep -Eq '^[0-9A-Fa-f]{8}(-[0-9A-Fa-f]{4}){3}-[0-9A-Fa-f]{12}$'; then
  printf 'Pass the UDID of a booted, disposable iOS simulator.\n' >&2
  exit 1
fi
xcrun simctl getenv "$device" SIMULATOR_DEVICE_NAME >/dev/null

mkdir -p "$root/artifacts"
probe=$(mktemp -d "$root/artifacts/ios-native-plugin.XXXXXX")
output="$probe/build"
app_id=org.sharpite.iosnativeplugindemo
log="$probe/console.log"
pass='PASS: iOS Swift plugin returned and emitted a delegate event'
fail='FAIL: iOS Swift plugin did not return and emit the expected values'

dotnet build "$root/samples/Sharpite.iOSNativePluginDemo/Sharpite.iOSNativePluginDemo.csproj" -c Release -r "$rid" -o "$output"
app="$output/Sharpite.iOSNativePluginDemo.app"
test -f "$app/Frameworks/SharpiteGreeting.framework/SharpiteGreeting"
xcrun simctl install "$device" "$app"
xcrun simctl launch --terminate-running-process --console "$device" "$app_id" --sharpite-smoke >"$log" 2>&1 &
launcher=$!
trap 'xcrun simctl terminate "$device" "$app_id" >/dev/null 2>&1 || true; wait "$launcher" || true' EXIT
for _ in $(seq 1 60); do
  if grep -Fq "$pass" "$log"; then
    printf '%s\n' "$pass"
    exit 0
  fi
  if grep -Fq "$fail" "$log" || ! kill -0 "$launcher" 2>/dev/null; then
    break
  fi
  sleep 1
done
cat "$log" >&2
exit 1
