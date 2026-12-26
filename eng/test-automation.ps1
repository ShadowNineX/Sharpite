# The package suite creates this disposable Vite starter and installs the candidate package.
param([Parameter(Mandatory)][string] $Project)
$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
$starter = (Resolve-Path -LiteralPath $Project).Path
if ((Split-Path -Leaf $starter) -cne 'Examplevite' -or
    !(Test-Path -LiteralPath "$starter/../NuGet.Config") -or
    !(Test-Path -LiteralPath "$starter/frontend/test/mock.mjs")) {
    throw 'Expected a disposable installed-package test fixture.'
}
$program = Get-Content -Raw -LiteralPath "$starter/backend/Program.cs"
Set-Content -LiteralPath "$starter/backend/Program.cs" -Value ($program.Replace('app.Run();', @'
#if SHARPITE_AUTOMATION
app.EnableAutomation();
#endif
app.Run();
'@))
$config = Get-Content -LiteralPath "$starter/frontend/vite.config.ts" -Raw
Set-Content -LiteralPath "$starter/frontend/vite.config.ts" -Value ($config.Replace('sharpite()', "sharpite({ automationEntry: '/test/automation.js' })"))
Set-Content -LiteralPath "$starter/frontend/test/automation.js" -Value @'
import { greet, requests } from '@sharpite/bindings';
import { createAutomationHandler } from '@sharpite/vite/automation';
const changes = new EventTarget();
document.querySelector('#name').addEventListener('dragstart', e => e.dataTransfer.setData('text/plain', 'moved'));
document.querySelector('#result').addEventListener('dragover', e => e.preventDefault());
document.querySelector('#result').addEventListener('drop', e => e.target.dataset.drop = e.dataTransfer.getData('text/plain'));
let failures = 0;
const handle = createAutomationHandler({
  commands: {
    greet: name => greet(String(name)),
    fail: () => { failures++; throw new Error('Rejected'); },
    failureCount: () => failures,
  },
  events: {
    changed: {
      emit: payload => changes.dispatchEvent(new CustomEvent('changed', { detail: payload })),
      subscribe(receive) {
        const onChange = event => receive(event.detail);
        changes.addEventListener('changed', onChange);
        return () => changes.removeEventListener('changed', onChange);
      },
    },
  },
});
// Force the native window to become ready before the page registers its handler.
setTimeout(() => requests.sharpiteAutomation.handle(handle), 750);
'@
Set-Content -LiteralPath "$starter/frontend/test/drive.mjs" -Value @'
import assert from 'node:assert/strict';
import { Readable, PassThrough } from 'node:stream';
import { launchApp, serveMcp } from '@sharpite/vite/driver';

const app = await launchApp(process.argv[2]);
try {
  const info = await app.call('app_info');
  assert.deepEqual(info.windows, ['main']);
  await assert.rejects(app.call('window_control', { action: 'zoom', percent: -1 }));
  await app.call('window_control', { action: 'title', title: 'Driven' });
  assert.equal((await app.call('windows_list'))[0].title, 'Driven');
  await assert.rejects(app.call('dom_query', { selector: 'h1', window: 'unknown' }), /Unknown local window/);
  await app.call('keyboard_type', { window: 'main', selector: '#name', text: 'Ada', clear: true });
  await app.call('mouse_click', { selector: '#greet' });
  await app.call('wait_for', { selector: '#result', text: 'Hello, Ada!' });
  const elements = await app.call('dom_query', { selector: '#result' });
  assert.equal(elements[0].text, 'Hello, Ada!');
  const drag = await app.call('mouse_drag', { selector: '#name', to: '#result' });
  assert.equal(drag.dropped, true);
  assert.match(await app.call('dom_html', { selector: '#result' }), /data-drop="moved"/);
  const [event] = await Promise.all([
    app.call('wait_for_event', { name: 'changed', timeoutMs: 3000 }),
    app.call('emit_event', { name: 'changed', payload: { count: 42 } }),
  ]);
  assert.deepEqual(event, { count: 42 });
  await assert.rejects(app.call('emit_event', { name: 'unknown' }));
  assert.equal(await app.call('call_bound_method', { method: 'greet', args: ['Mila'] }), 'Hello, Mila!');
  await assert.rejects(app.call('call_bound_method', { method: 'fail', args: [] }), /Frontend handler failed/);
  assert.equal(await app.call('call_bound_method', { method: 'failureCount', args: [] }), 1);
  await assert.rejects(app.call('call_bound_method', { method: 'unlisted', args: [] }));
  const messages = [
    { id: 1, method: 'initialize', params: { protocolVersion: '2025-11-25', capabilities: {}, clientInfo: { name: 'probe', version: '1' } } },
    { method: 'notifications/initialized' },
    { id: 2, method: 'tools/list' },
    { id: 3, method: 'tools/call', params: { name: 'dom_query', arguments: { selector: '#result' } } },
    { id: 4, method: 'tools/call', params: { name: 'window_control', arguments: { action: 'close' } } },
  ];
  const input = Readable.from(messages.map(msg => JSON.stringify({ jsonrpc: '2.0', ...msg }) + '\n'));
  const output = new PassThrough();
  let transcript = '';
  output.on('data', data => transcript += data);
  await serveMcp(app, ['dom_query'], input, output);
  const results = transcript.trim().split('\n').map(line => JSON.parse(line));
  assert.deepEqual(results.map(r => r.id), [1, 2, 3, 4]);
  assert.deepEqual(results[1].result.tools.map(t => t.name), ['dom_query']);
  assert.match(results[2].result.content[0].text, /Hello, Ada!/);
  assert.equal(results[3].error.code, -32602);
  await assert.rejects(app.call('windows_list'), /closed/);
} finally {
  await app.close();
}
console.log('PASS: installed Debug app, native window, DOM interaction, drag, events, generated service and MCP allowlist');
'@
dotnet build $starter --no-restore -p:SharpiteAutomation=true -warnaserror
node "$starter/frontend/test/drive.mjs" "$starter/bin/Debug/net11.0/Examplevite"
foreach ($options in @(@('build', '-c', 'Release', '-p:SharpiteAutomation=true'),
                       @('publish', '-c', 'Debug', '-p:SharpiteAutomation=true'),
                       @('publish', '-c', 'Debug', '--no-build', '-p:PublishSingleFile=false'))) {
    $PSNativeCommandUseErrorActionPreference = $false
    $log = dotnet @options $starter --no-restore 2>&1 | Out-String
    if (!$LASTEXITCODE -or $log -notmatch 'SHARPITE014') { throw "Expected automation rejection for $options." }
    $PSNativeCommandUseErrorActionPreference = $true
}
dotnet build $starter --no-restore -warnaserror
if (Select-String -Quiet 'sharpiteAutomation' "$starter/obj/Debug/net11.0/sharpite/bindings.js") {
    throw 'Automation remained in the default client.'
}
if (Get-ChildItem "$starter/obj/Debug/net11.0/sharpite/vite/assets/*.js" | Select-String 'screenshot_dom') {
    throw 'An ordinary build included the automation entry.'
}
Write-Host 'PASS: Release and publish refused the driver and a normal Debug rebuild excluded it.'
