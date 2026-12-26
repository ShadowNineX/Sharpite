#!/bin/sh
# Read-only service probes. Never register a login item or request permission.
set -eu
if [ "$(uname -s)" != Darwin ]; then echo 'This probe requires macOS.' >&2; exit 1; fi
if [ "$#" -lt 3 ]; then echo 'Usage: test-login-item.sh PACKAGE_FEED VERSION CLI [CLI_ARGS...]' >&2; exit 2; fi
feed=$(cd "$1" && pwd -P); version=$2; shift 2
case "$version" in ''|*[!A-Za-z0-9.+-]*) echo 'Invalid package version.' >&2; exit 2 ;; esac
candidate="$feed/Sharpite.$version.nupkg"
test -f "$candidate" || { echo 'Missing candidate package.' >&2; exit 1; }
case "$(uname -m)" in arm64) rid=osx-arm64 ;; x86_64) rid=osx-x64 ;; *) echo 'Unsupported architecture.' >&2; exit 1 ;; esac
root=$(CDPATH= cd -- "$(dirname -- "$0")/../.." && pwd -P)
mkdir -p "$root/artifacts"
work=$(mktemp -d "$root/artifacts/macos-login.XXXXXXXX")
cache=${NUGET_PACKAGES:-"$HOME/.nuget/packages"}
test -d "$cache" || { echo 'A populated local NuGet cache is required.' >&2; exit 1; }
mkdir -p "$work/app/backend" "$work/app/frontend" "$work/nuget" "$work/home"
export NUGET_PACKAGES="$work/nuget" NUGET_HTTP_CACHE_PATH="$work/http-cache" DOTNET_CLI_HOME="$work/home"
export DOTNET_CLI_TELEMETRY_OPTOUT=1 DOTNET_GENERATE_ASPNET_CERTIFICATE=false DOTNET_ADD_GLOBAL_TOOLS_TO_PATH=false
cat > "$work/app/LoginProbe.csproj" <<EOF
<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFramework>net11.0</TargetFramework><OutputType>Exe</OutputType><ImplicitUsings>enable</ImplicitUsings><Nullable>enable</Nullable><SharpiteFrontend>Html</SharpiteFrontend></PropertyGroup><ItemGroup><PackageReference Include="Sharpite" Version="$version" /></ItemGroup></Project>
EOF
cat > "$work/app/backend/Program.cs" <<'EOF'
using Sharpite;
var status = MacLoginItem.GetStatus();
Console.WriteLine($"LOGIN ITEM STATUS: {status}");
if (status == MacLoginItemStatus.Unavailable || !Enum.IsDefined(status)) return 1;
Console.WriteLine("PASS: read-only main app login item status");
using var app = SharpiteApp.CreateBuilder(args).Identity("org.sharpite.loginprobe", "Login Probe").Build();
int result = 1;
app.WindowReady += async window =>
{
    try
    {
        var permission = await app.Notifications.GetPermissionAsync();
        if (permission is DesktopNotificationStatus.Allowed or DesktopNotificationStatus.Denied or DesktopNotificationStatus.Undetermined)
        {
            Console.WriteLine($"PASS: read-only notification permission {permission}");
            result = 0;
        }
    }
    catch (Exception ex) { Console.Error.WriteLine(ex.Message); }
    finally { app.Quit(); }
};
app.Run();
return result;
EOF
printf '%s\n' '<!doctype html><title>Login item status probe</title>' > "$work/app/frontend/index.html"
cat > "$work/manifest.json" <<'EOF'
{"identifier":"org.sharpite.loginprobe","name":"Login Probe","executable":"LoginProbe","version":"1.0.0"}
EOF
dotnet restore "$work/app/LoginProbe.csproj" --runtime "$rid" --source "$feed" --source "$cache" \
  -p:SelfContained=true -p:PublishSingleFile=true
restored=$(find "$work/nuget/sharpite" -type f -name 'sharpite.*.nupkg' -print)
test "$(printf '%s\n' "$restored" | wc -l | tr -d ' ')" -eq 1 && test -f "$restored" || { echo 'Expected one restored Sharpite package.' >&2; exit 1; }
test "$(shasum -a 256 "$candidate" | cut -d ' ' -f 1)" = "$(shasum -a 256 "$restored" | cut -d ' ' -f 1)" || {
  echo 'Restored package does not match the candidate.' >&2; exit 1;
}
dotnet publish "$work/app/LoginProbe.csproj" -c Release -r "$rid" --self-contained true --no-restore -o "$work/publish" \
  -p:PublishSingleFile=true -p:DebugType=None -p:DebugSymbols=false -p:SharpiteAssetMode=Embedded
sh "$root/eng/macos/stage-code.sh" "$work/publish" "$work/code"
"$@" bundle app --input "$work/code" --manifest "$work/manifest.json" --output "$work/Login Probe.app"
app="$work/Login Probe.app"
# Sign copied standalone native files before the main app. No identity or keychain setup is required.
find "$app/Contents" -type f -print | while IFS= read -r candidate; do
  [ "$candidate" = "$app/Contents/MacOS/LoginProbe" ] && continue
  if file -b "$candidate" | grep -q 'Mach-O'; then codesign --force --sign - --timestamp=none "$candidate"; fi
done
codesign --force --sign - --timestamp=none "$app"
codesign --verify --deep --strict --verbose=2 "$app"
: > "$work/stdout"; : > "$work/stderr"
/usr/bin/open -n -W -a "$app" --stdout "$work/stdout" --stderr "$work/stderr" &
pid=$!
( sleep 60; kill "$pid" 2>/dev/null || : ) &
watchdog=$!
status=0; wait "$pid" || status=$?
kill "$watchdog" 2>/dev/null || :; wait "$watchdog" 2>/dev/null || :
cat "$work/stdout" "$work/stderr"
test "$status" -eq 0 || { echo 'Login status probe failed or timed out.' >&2; exit 1; }
grep -Fx 'PASS: read-only main app login item status' "$work/stdout" >/dev/null || { echo 'Status probe marker missing.' >&2; exit 1; }
grep -F 'PASS: read-only notification permission ' "$work/stdout" >/dev/null || { echo 'Notification status marker missing.' >&2; exit 1; }
echo "PASS: signed macOS login item status probe ($work)"
