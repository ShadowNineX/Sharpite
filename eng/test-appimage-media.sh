#!/bin/sh
# Build a disposable media probe from an existing local Sharpite package and local NuGet cache.
set -eu
if [ "$#" -lt 4 ]; then echo 'Usage: test-appimage-media.sh PACKAGE_FEED VERSION RUNTIME CLI [CLI_ARGS...]' >&2; exit 2; fi
feed=$(CDPATH= cd -- "$1" && pwd -P); version=$2; runtime=$3; shift 3
case "$version" in ''|*[!A-Za-z0-9.+-]*) echo 'Invalid package version.' >&2; exit 2 ;; esac
case "$(uname -m)" in x86_64) rid=linux-x64 ;; aarch64) rid=linux-arm64 ;; *) echo 'Unsupported architecture.' >&2; exit 1 ;; esac
repo=$(CDPATH= cd -- "$(dirname -- "$0")/.." && pwd -P)
cache=${SHARPITE_APPIMAGE_NUGET_CACHE:-"$HOME/.nuget/packages"}
test -d "$cache" || { echo 'A populated local NuGet cache is required.' >&2; exit 1; }
candidate="$feed/Sharpite.$version.nupkg"
test -f "$candidate" || { echo "Missing exact candidate package: $candidate" >&2; exit 1; }
work=$(mktemp -d "${TMPDIR:-/tmp}/sharpite-appimage-media.XXXXXXXX")
mkdir -p "$work/app/backend" "$work/app/frontend" "$work/nuget" "$work/home" "$work/config" "$work/data" "$work/cache"
export NUGET_PACKAGES="$work/nuget" NUGET_HTTP_CACHE_PATH="$work/http-cache" DOTNET_CLI_HOME="$work/home"
export DOTNET_CLI_TELEMETRY_OPTOUT=1 DOTNET_GENERATE_ASPNET_CERTIFICATE=false DOTNET_ADD_GLOBAL_TOOLS_TO_PATH=false
export XDG_CONFIG_HOME="$work/config" XDG_DATA_HOME="$work/data" XDG_CACHE_HOME="$work/cache"
cat > "$work/app/MediaProbe.csproj" <<EOF
<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFramework>net11.0</TargetFramework><OutputType>Exe</OutputType><ImplicitUsings>enable</ImplicitUsings><Nullable>enable</Nullable><SharpiteFrontend>Html</SharpiteFrontend></PropertyGroup><ItemGroup><PackageReference Include="Sharpite" Version="$version" /></ItemGroup></Project>
EOF
cp "$repo/samples/SmokeTest.cs" "$work/app/backend/SmokeTest.cs"
cat > "$work/app/backend/Program.cs" <<'EOF'
using Sharpite;
using Sharpite.Samples;
using var app = SharpiteApp.CreateBuilder().Identity("org.sharpite.probe.appimage-media", "AppImage media probe").Build();
Environment.ExitCode = 1;
using var smoke = new SmokeTest(TimeProvider.System, 25, error =>
{
    if (error is null) { Console.WriteLine("PASS: bundled GStreamer played the silent WAV fixture"); Environment.ExitCode = 0; }
    else Console.Error.WriteLine(error);
    app.Quit();
});
Probe.Test = smoke;
app.Error += error => smoke.Fail($"{error.Source}: {error.Message}");
app.WindowReady += _ => smoke.Begin("silent bundled media playback");
app.Run();
/// <summary>Reports the media playback result.</summary>
public static class Probe
{
    internal static SmokeTest Test = null!;
    /// <summary>Completes the test after playback or an error.</summary>
    /// <param name="error">An error message, or null on success.</param>
    [JsFunction] public static void Finish(string? error) { if (error is null) Test.Pass(); else Test.Fail(error); }
}
EOF
cat > "$work/app/frontend/index.html" <<'EOF'
<!doctype html><meta charset="utf-8"><title>AppImage media probe</title>
<script type="module">
import {finish} from './sharpite/bindings.js';
const bytes = new Uint8Array(44 + 16000), header = new DataView(bytes.buffer);
const text = (offset, value) => bytes.set(new TextEncoder().encode(value), offset);
text(0, 'RIFF'); header.setUint32(4, bytes.length - 8, true); text(8, 'WAVE');
text(12, 'fmt '); header.setUint32(16, 16, true); header.setUint16(20, 1, true);
header.setUint16(22, 1, true); header.setUint32(24, 8000, true); header.setUint32(28, 16000, true);
header.setUint16(32, 2, true); header.setUint16(34, 16, true);
text(36, 'data'); header.setUint32(40, bytes.length - 44, true);
const url = URL.createObjectURL(new Blob([bytes], {type: 'audio/wav'}));
const audio = new Audio(url); audio.muted = true;
try {
  let advanced = false;
  audio.addEventListener('timeupdate', () => { if (audio.currentTime > 0) advanced = true; });
  const ended = new Promise((resolve, reject) => {
    audio.addEventListener('ended', resolve, {once: true});
    audio.addEventListener('error', () => reject(new Error(audio.error?.message || 'Audio error')), {once: true});
  });
  await Promise.all([audio.play(), ended]);
  if (!advanced || Math.abs(audio.duration - 1) > 0.01 || audio.currentTime < 0.99) throw new Error('WAV did not advance and finish');
  await finish(null);
} catch (error) { await finish(String(error)); }
finally { URL.revokeObjectURL(url); }
</script>
EOF
cp "$repo/src/Sharpite.Build/sharpite.png" "$work/icon.png"
cat > "$work/appimage.json" <<'EOF'
{"package":"sharpite-media-probe","version":"1.0.0","name":"Sharpite media probe","executable":"MediaProbe","icon":"icon.png","bundleMediaFramework":true}
EOF
dotnet restore "$work/app/MediaProbe.csproj" --runtime "$rid" --source "$feed" --source "$cache"
restored=$(find "$work/nuget/sharpite" -type f -name 'sharpite.*.nupkg' -print)
test "$(printf '%s\n' "$restored" | wc -l | tr -d ' ')" -eq 1 && test -f "$restored" || { echo 'Expected one restored Sharpite package.' >&2; exit 1; }
expected=$(sha256sum "$candidate" | cut -d ' ' -f 1)
actual=$(sha256sum "$restored" | cut -d ' ' -f 1)
test "$expected" = "$actual" || { echo 'Restored Sharpite package does not match the selected candidate.' >&2; exit 1; }
echo "Verified candidate package SHA-256: $actual"
dotnet publish "$work/app/MediaProbe.csproj" -c Release -r "$rid" --self-contained true --no-restore -o "$work/publish"
"$@" bundle appimage --input "$work/publish" --manifest "$work/appimage.json" --runtime "$runtime" --output "$work/MediaProbe.AppImage"
export GST_PLUGIN_PATH_1_0='' GST_REGISTRY_1_0="$work/gst-registry.bin" APPIMAGE_EXTRACT_AND_RUN=1
if ! timeout -k 5s 90s "$work/MediaProbe.AppImage" > "$work/run.log" 2>&1; then cat "$work/run.log" >&2; exit 1; fi
cat "$work/run.log"
grep -Fx 'PASS: bundled GStreamer played the silent WAV fixture' "$work/run.log" >/dev/null || { echo 'Media playback marker missing.' >&2; exit 1; }
echo "PASS: bundled AppImage media playback ($work)"
