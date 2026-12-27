#!/usr/bin/env bash
set -euo pipefail

# Run inside a graphical Linux desktop (or a private Xvfb/D-Bus session).
# WebKitWebDriver must match the installed WebKitGTK runtime.
root=$(cd "$(dirname "$0")/.." && pwd)
driver=${1:-WebKitWebDriver}
command -v "$driver" >/dev/null
command -v dotnet >/dev/null
command -v cargo >/dev/null
command -v python3 >/dev/null
probe="$root/artifacts/webdriver-linux-$(python3 -c 'import uuid; print(uuid.uuid4().hex)')"
mkdir -p "$probe/frontend" "$probe/profile/data" "$probe/profile/cache" "$probe/profile/config" "$probe/profile/state"
cat > "$probe/WebDriverProbe.csproj" <<'EOF'
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup><OutputType>Exe</OutputType></PropertyGroup>
  <ItemGroup><ProjectReference Include="../../src/Sharpite/Sharpite.csproj" /></ItemGroup>
  <Import Project="../../src/Sharpite.Build/Sharpite.targets" />
</Project>
EOF
cat > "$probe/Program.cs" <<'EOF'
using Sharpite;
using var app = SharpiteApp.CreateBuilder(args)
    .Identity("org.sharpite.probe.webdriver." + Guid.NewGuid().ToString("N"), "WebDriver probe")
    .MainWindow(w => w.Profile("webdriver-probe"))
    .Build();
app.Run();
/// <summary>Provides a native response to the WebDriver test page.</summary>
public static class Probe
{
    /// <summary>Returns the value used to verify the generated binding.</summary>
    [JsFunction]
    public static string Respond() => "bridge ok";
}
EOF
cat > "$probe/frontend/index.html" <<'EOF'
<!doctype html><meta charset="utf-8"><title>WebDriver probe</title>
<button id="button">Click</button><output id="result">waiting</output>
<script type="module">
import { respond } from '/sharpite/bindings.js';
document.querySelector('#button').addEventListener('click', async event => {
  document.querySelector('#result').textContent = `${event.isTrusted ? 'trusted click' : 'synthetic click'}: ${await respond()}`;
});
document.querySelector('#button').id = 'ready';
</script>
EOF
CARGO_TARGET_DIR="$probe/native" cargo build --locked --manifest-path "$root/rust/Cargo.toml" --lib --features linux-webdriver-test
dotnet publish "$probe/WebDriverProbe.csproj" -c Debug -r "linux-$(uname -m | sed -e 's/x86_64/x64/' -e 's/aarch64/arm64/')" --self-contained true -o "$probe/app" -p:_SpNative="$probe/native/debug" -m:1 -p:UseSharedCompilation=false -v:q
export SHARPITE_LINUX_WEBDRIVER=1 XDG_DATA_HOME="$probe/profile/data" XDG_CACHE_HOME="$probe/profile/cache" XDG_CONFIG_HOME="$probe/profile/config" XDG_STATE_HOME="$probe/profile/state"
python3 - "$driver" "$probe/app/WebDriverProbe" <<'PY'
import json, os, signal, socket, subprocess, sys, time, urllib.request

driver, app = sys.argv[1:]
with socket.socket() as sock:
    sock.bind(('127.0.0.1', 0))
    port = sock.getsockname()[1]
base = f'http://127.0.0.1:{port}'
process = subprocess.Popen([driver, f'--port={port}', '--host=local'], start_new_session=True)
session = None
teardown_error = None
def call(method, path, body=None, timeout=15):
    data = None if body is None else json.dumps(body).encode()
    request = urllib.request.Request(base + path, data=data, method=method, headers={'Content-Type': 'application/json'})
    with urllib.request.urlopen(request, timeout=timeout) as response:
        return json.load(response)['value']
try:
    for _ in range(100):
        try:
            call('GET', '/status', timeout=1)
            break
        except OSError:
            if process.poll() is not None:
                raise RuntimeError('WebKitWebDriver exited before becoming ready')
            time.sleep(.1)
    else:
        raise RuntimeError('WebKitWebDriver did not become ready')
    session = call('POST', '/session', {'capabilities': {'alwaysMatch': {
        'webkitgtk:browserOptions': {'binary': app}}}}, timeout=60)['sessionId']
    prefix = f'/session/{session}'
    call('POST', prefix + '/timeouts', {'implicit': 10000})
    key = 'element-6066-11e4-a52e-4f735466cecf'
    button = call('POST', prefix + '/element', {'using': 'css selector', 'value': '#ready'})[key]
    call('POST', prefix + f'/element/{button}/click', {})
    result = call('POST', prefix + '/element', {'using': 'css selector', 'value': '#result'})[key]
    text = ''
    for _ in range(100):
        text = call('GET', prefix + f'/element/{result}/text')
        if text == 'trusted click: bridge ok':
            break
        time.sleep(.1)
    if text != 'trusted click: bridge ok':
        raise RuntimeError(f'Unexpected click result: {text}')
finally:
    if session:
        try:
            call('DELETE', f'/session/{session}')
        except Exception as error:
            teardown_error = error
    try:
        os.killpg(process.pid, signal.SIGTERM)
    except ProcessLookupError:
        pass
    try:
        process.wait(timeout=10)
    except subprocess.TimeoutExpired:
        os.killpg(process.pid, signal.SIGKILL)
        process.wait()
    if teardown_error is not None:
        raise RuntimeError(f'Could not close the WebDriver session: {teardown_error}') from teardown_error
print('PASS: WebKitWebDriver delivered a trusted click, the generated native binding responded, and the session closed.')
PY
