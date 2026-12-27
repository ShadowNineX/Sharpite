#!/usr/bin/env bash
set -euo pipefail
# Run inside a graphical Linux session. The monitor uses a new private session bus.
root=$(cd "$(dirname "$0")/.." && pwd)
case $(uname -m) in
  x86_64) rid=linux-x64 ;;
  aarch64) rid=linux-arm64 ;;
  *) echo "Unsupported Linux architecture" >&2; exit 1 ;;
esac
native=$(realpath "${1:-$root/artifacts/native/$rid}")
mkdir -p "$root/artifacts"
probe=$(mktemp -d "$root/artifacts/linux-launcher-XXXXXXXX")
mkdir -p "$probe/frontend" "$probe/profile/"{data,cache,config,state,tmp}
cp "$root/samples/Sharpite.Demo/Sharpite.Demo.csproj" "$probe/LauncherProbe.csproj"
cat > "$probe/frontend/index.html" <<'EOF'
<!doctype html><meta charset="utf-8"><title>Linux launcher probe</title>
EOF
cat > "$probe/Program.cs" <<'EOF'
using Sharpite;
using Sharpite.Samples;

using var app = SharpiteApp.CreateBuilder()
    .Identity("org.sharpite.probe.launcher." + Guid.NewGuid().ToString("N"), "Linux launcher probe")
    .UseLinuxLauncher("org.sharpite.probe.launcher.desktop")
    .Build();
Environment.ExitCode = 1;
using var smoke = new SmokeTest(TimeProvider.System, 35, error =>
{
    if (error is null) { Console.WriteLine("PASS: managed launcher updates completed"); Environment.ExitCode = 0; }
    else Console.Error.WriteLine(error);
    app.Quit();
});
app.Error += error => smoke.Fail($"{error.Source}: {error.Message}");
app.WindowReady += window => _ = Verify(window);
smoke.Begin("WebKitGTK page and launcher updates");
app.Run();

async Task Verify(Window window)
{
    try
    {
        await window.SetProgressAsync(37);
        await window.SetBadgeAsync("91");
        await window.ClearProgressAsync();
        await window.SetBadgeAsync("");
        try
        {
            await window.SetBadgeAsync("invalid");
            throw new InvalidOperationException("Linux unexpectedly accepted a nonnumeric badge.");
        }
        catch (PlatformNotSupportedException) { }
        await Task.Delay(350);
        smoke.Pass();
    }
    catch (Exception ex) { smoke.Fail(ex.Message); }
}
EOF
export DOTNET_GENERATE_ASPNET_CERTIFICATE=false DOTNET_CLI_TELEMETRY_OPTOUT=1
dotnet build "$probe/LauncherProbe.csproj" -c Debug --artifacts-path "$probe/build" -p:_SpNative="$native" -p:UseSharedCompilation=false -m:1 -v:q
export XDG_DATA_HOME="$probe/profile/data" XDG_CACHE_HOME="$probe/profile/cache" XDG_CONFIG_HOME="$probe/profile/config" XDG_STATE_HOME="$probe/profile/state" TMPDIR="$probe/profile/tmp"
dbus-run-session -- bash -euo pipefail -s -- "$probe" <<'BASH'
  probe=$1
  log=$probe/launcher.log
  dbus-monitor --session "type=signal,interface=com.canonical.Unity.LauncherEntry,member=Update" "type=signal,interface=org.sharpite.Test,member=Ready" > "$log" &
  monitor=$!
  trap 'kill "$monitor" 2>/dev/null || true; wait "$monitor" 2>/dev/null || true' EXIT
  for ((try=0; try<30; ++try)); do
    dbus-send --session --type=signal /org/sharpite/Test org.sharpite.Test.Ready
    if grep -Fq "member=Ready" "$log"; then break; fi
    sleep 0.1
  done
  grep -Fq "member=Ready" "$log"
  timeout -k 5s 45s "$probe/build/bin/LauncherProbe/debug/LauncherProbe"
  python3 - "$log" <<'PYTHON'
import re
import sys

with open(sys.argv[1], encoding="utf-8") as source:
    log = source.read()
updates = re.findall(r"member=Update\n(.*?)(?=\nsignal |\Z)", log, re.S)
expected = [
    (("progress", "double 0.37"), ("progress-visible", "boolean true")),
    (("count", "int64 91"), ("count-visible", "boolean true")),
    (("progress", "double 0"), ("progress-visible", "boolean false")),
    (("count", "int64 0"), ("count-visible", "boolean false")),
]
assert len(updates) == len(expected), (len(updates), len(expected))
for update, properties in zip(updates, expected):
    assert '"application://org.sharpite.probe.launcher.desktop"' in update, update
    for key, value in properties:
        assert re.search(fr'string "{key}"\s+variant\s+{re.escape(value)}(?:\s|$)', update), update
print("PASS: isolated D-Bus received typed launcher progress, badge and independent clearing")
PYTHON
BASH
