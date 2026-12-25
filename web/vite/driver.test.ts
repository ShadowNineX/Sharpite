import { Readable, PassThrough } from 'node:stream';
import { expect, it, vi } from 'vitest';
import { launchApp, serveMcp } from './driver.ts';

function session(messages: unknown[], allowed = ['dom_query']) {
  const app = { call: vi.fn(async () => ['result']), close: vi.fn(async () => {}) };
  const input = Readable.from(messages.map(msg => JSON.stringify(msg) + '\n'));
  const output = new PassThrough();
  let transcript = '';
  output.on('data', data => transcript += data);
  return {
    app, done: serveMcp(app, allowed, input, output),
    replies: () => transcript.trim().split('\n').map(line => JSON.parse(line)),
  };
}

const initialize = { jsonrpc: '2.0', method: 'initialize', id: 1, params: { protocolVersion: '2025-11-25' } };
const initialized = { jsonrpc: '2.0', method: 'notifications/initialized' };
const call = { jsonrpc: '2.0', method: 'tools/call', params: { name: 'dom_query', arguments: { selector: 'button' } } };

it('propagates a missing apphost without waiting for the launch timeout', async () => {
  await expect(launchApp('./missing-test-apphost')).rejects.toMatchObject({ code: 'ENOENT' });
});

it('closes the child exactly once and rejects outstanding commands', async () => {
  const app = await launchApp(process.execPath, ['-e',
    'console.log(\'SHARPITE_AUTOMATION {"ready":true}\'); process.stdin.resume();']);
  const pending = app.call('app_info');
  const first = app.close();
  expect(app.close()).toBe(first);
  await expect(pending).rejects.toThrow('closed');
  await first;
  await expect(app.call('app_info')).rejects.toThrow('closed');
});

it('allows only selected tools after initialization and ignores call notifications', async () => {
  const { app, done, replies } = session([
    { ...call, id: 0 }, initialize, initialized, call,
    { ...call, id: 2, params: { name: 'window_control', arguments: { action: 'close' } } },
    { ...call, id: 'check' },
  ]);
  await done;
  expect(app.call.mock.calls).toEqual([['dom_query', { selector: 'button' }]]);
  expect(replies().map(item => item.id)).toEqual([0, 1, 2, 'check']);
  expect(replies()[0].error.code).toBe(-32002);
  expect(replies()[2].error.code).toBe(-32602);
  expect(app.close).toHaveBeenCalledOnce();
});

it('fails closed on a misspelled tool and closes the app', async () => {
  const { app, done } = session([], ['dom_query', 'unknown']);
  await expect(done).rejects.toThrow('known MCP tools');
  expect(app.close).toHaveBeenCalledOnce();
});

it('allows a later MCP emission to resolve an earlier event wait', async () => {
  const { app, done, replies } = session([
    initialize, initialized,
    { ...call, id: 2, params: { name: 'wait_for_event', arguments: { name: 'changed' } } },
    { ...call, id: 3, params: { name: 'emit_event', arguments: { name: 'changed' } } },
  ], ['wait_for_event', 'emit_event']);
  let release!: () => void;
  app.call.mockImplementationOnce(() => new Promise(resolve => { release = () => resolve(['event']); }));
  app.call.mockImplementationOnce(async () => { release(); return ['sent']; });
  await done;
  expect(replies().find(item => item.id === 2).result.content[0].text).toBe('["event"]');
  expect(replies().find(item => item.id === 3).result.content[0].text).toBe('["sent"]');
  expect(app.close).toHaveBeenCalledOnce();
});

it('reports execution failures as tool errors and retains a usable session', async () => {
  const { app, done, replies } = session([initialize, initialized, { ...call, id: 2 }, { ...call, id: 3 }]);
  app.call.mockRejectedValueOnce(new Error('Missing element'));
  await done;
  expect(replies()[1].result.isError).toBe(true);
  expect(replies()[2].result.content[0].text).toBe('["result"]');
});
