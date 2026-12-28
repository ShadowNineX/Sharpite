#!/bin/sh
# Exercise a LaunchAgent in a fixture profile without loading it into launchd.
set -eu
if [ "$(uname -s)" != Darwin ]; then echo 'This probe requires macOS.' >&2; exit 1; fi
case "$(uname -m)" in arm64) rid=osx-arm64 ;; x86_64) rid=osx-x64 ;; *) echo 'Unsupported architecture.' >&2; exit 1 ;; esac

root=$(CDPATH= cd -- "$(dirname -- "$0")/../.." && pwd -P)
umask 077
mkdir -p "$root/artifacts"
work=$(mktemp -d "$root/artifacts/macos-startup.XXXXXXXX")
bundle="$work/Startup Probe.app"
mkdir -p "$work/project" "$bundle/Contents/MacOS"

cat > "$work/project/AutostartProbe.csproj" <<'EOF'
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <OutputType>Exe</OutputType>
    <TargetFramework>net11.0</TargetFramework>
    <AssemblyName>Sharpite.Tests</AssemblyName>
    <ImplicitUsings>enable</ImplicitUsings>
    <Nullable>enable</Nullable>
  </PropertyGroup>
  <ItemGroup>
    <ProjectReference Include="../../../src/Sharpite/Sharpite.csproj" />
  </ItemGroup>
</Project>
EOF

cat > "$work/project/Program.cs" <<'EOF'
using System.Runtime.InteropServices;
using System.Text.Json;
using Sharpite;

const string childMarker = "PASS: fixture app received the LaunchAgent argument vector";
string[] launchArguments = ["--autostart-child", "", "two words", "a\tb\r\nc\nd", "quoted \" & < > \\ $HOME", "日本語"];
if (args.FirstOrDefault() == launchArguments[0])
{
    Require(args.SequenceEqual(launchArguments), "The application received different launch arguments.");
    Console.WriteLine(childMarker);
    return;
}

Require(OperatingSystem.IsMacOS() && args.SequenceEqual([RuntimeInformation.RuntimeIdentifier]),
    "The application is not running on the expected native macOS runtime.");
const string appId = "org.sharpite.probe.autostart";
const string bundleId = "org.sharpite.probe.autostart.bundle";
string target = Environment.ProcessPath ?? throw new InvalidOperationException("The apphost path is unavailable.");
var executableDirectory = new FileInfo(target).Directory;
var bundleDirectory = executableDirectory?.Parent?.Parent;
var work = bundleDirectory?.Parent;
if (executableDirectory?.Name != "MacOS" || executableDirectory.Parent?.Name != "Contents" ||
    bundleDirectory?.Name != "Startup Probe.app" || work is null ||
    !work.Name.StartsWith("macos-startup.", StringComparison.Ordinal) || work.Parent?.Name != "artifacts")
    throw new InvalidOperationException("The application is outside its disposable fixture bundle.");

Require(MacStartup.LaunchTarget(appId, target, installed: true) == (target, bundleId),
    "Installed bundle target or bundle identifier differs.");
string directory = MacStartup.LaunchAgentsDirectory(Path.Combine(work.FullName, "profile"));
string label = MacStartup.Label(appId);
string path = Path.Combine(directory, label + ".plist");
Require(!MacStartup.Set(directory, appId, target, -1, []), "The fixture started enabled.");
try
{
    Require(MacStartup.Set(directory, appId, target, 1, ["--older-fixture"]), "Enable returned false.");
    Require(MacStartup.Set(directory, appId, target, -1, []), "The enabled fixture could not be read.");
    Require(MacStartup.Set(directory, appId, target, 1, launchArguments), "Updating the launch arguments failed.");
    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
    await MacSystemTool.RunAsync("/usr/bin/plutil", ["-lint", "--", path], timeout.Token);
    string json = await MacSystemTool.RunAsync("/usr/bin/plutil", ["-convert", "json", "-o", "-", "--", path], timeout.Token);
    using var plist = JsonDocument.Parse(json);
    var entry = plist.RootElement;
    Require(entry.GetProperty("Label").GetString() == label, "The plist label differs.");
    Require(entry.GetProperty("AssociatedBundleIdentifiers").GetString() == bundleId, "The plist bundle identifier differs.");
    Require(entry.GetProperty("RunAtLoad").GetBoolean(), "The plist is missing RunAtLoad.");
    Require(entry.GetProperty("LimitLoadToSessionType").GetString() == "Aqua", "The plist is not scoped to Aqua.");
    var vector = entry.GetProperty("ProgramArguments").Deserialize<string[]>() ??
        throw new InvalidOperationException("The plist argument vector is absent.");
    Require(vector.SequenceEqual(new[] { target }.Concat(launchArguments)), "The plist argument vector differs.");
    string result = await MacSystemTool.RunAsync(vector[0], vector[1..], timeout.Token);
    Require(result.Trim() == childMarker, "The application did not confirm the launch arguments.");
    Console.WriteLine(result.Trim());
}
finally
{
    Require(!MacStartup.Set(directory, appId, target, 0, []), "Disable reported the fixture was enabled.");
}
Require(!File.Exists(path) && !MacStartup.Set(directory, appId, target, -1, []), "The fixture survived disable.");
Console.WriteLine($"PASS: {RuntimeInformation.RuntimeIdentifier} LaunchAgent enable, update, native plist parse, direct app launch and disable");

static void Require(bool expected, string message)
{
    if (!expected)
        throw new InvalidOperationException(message);
}
EOF

cat > "$bundle/Contents/Info.plist" <<'EOF'
<?xml version="1.0" encoding="UTF-8"?>
<!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
<plist version="1.0">
<dict>
    <key>CFBundleExecutable</key>
    <string>Sharpite.Tests</string>
    <key>CFBundleIdentifier</key>
    <string>org.sharpite.probe.autostart.bundle</string>
    <key>CFBundlePackageType</key>
    <string>APPL</string>
</dict>
</plist>
EOF
/usr/bin/plutil -convert binary1 -- "$bundle/Contents/Info.plist"
dotnet publish "$work/project/AutostartProbe.csproj" -c Release -r "$rid" --self-contained true \
    -o "$bundle/Contents/MacOS" -p:UseSharedCompilation=false -v:q
"$bundle/Contents/MacOS/Sharpite.Tests" "$rid"
