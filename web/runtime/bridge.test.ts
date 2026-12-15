import { readFileSync } from 'node:fs';
import { runInNewContext } from 'node:vm';
import { describe, expect, it, vi } from 'vitest';
import { readHostMessage } from './protocol.js';

const call = { documentId: 'document-1', name: 'greet', id: 1 };

describe('TypeBox host protocol', () => {
  it.each([
    { ...call, kind: 'reply', data: null },
    { ...call, kind: 'reply', error: 'forbidden' },
    { ...call, kind: 'request', data: { query: 'hello' } },
    { ...call, kind: 'event', id: 0, data: [1, 2] },
    { ...call, kind: 'razor', id: 0, name: '', data: 'ipc' },
    { ...call, kind: 'navigate', id: 0, name: '', data: '/settings' },
  ])('accepts a valid $kind envelope', message => {
    expect(readHostMessage(JSON.stringify(message))).toEqual(message);
  });

  it.each([
    { ...call, kind: 'reply' },
    { ...call, kind: 'reply', error: 42 },
    { ...call, kind: 'reply', error: 'failed', data: 'ambiguous' },
    { ...call, kind: 'reply', id: '1', data: true },
    { ...call, kind: 'request', id: 0, data: {} },
    { ...call, kind: 'request', id: 1.5, data: {} },
    { ...call, kind: 'request', id: Number.MAX_SAFE_INTEGER + 1, data: {} },
    { ...call, kind: 'event', id: 0, name: '', data: 1 },
    { ...call, kind: 'event', id: 0, documentId: '', data: 1 },
    { ...call, kind: 'navigate', name: '', id: 0, data: 1 },
    { ...call, kind: 'razor', name: '', id: 0, data: {} },
    { ...call, kind: 'unexpected', data: true },
  ])('ignores malformed $kind envelopes', message => {
    expect(readHostMessage(JSON.stringify(message))).toBeUndefined();
  });

  it('ignores non-string transport data and malformed JSON', () => {
    for (const input of [null, 1, {}, [], 'null', '[]', '', '{', 'invalid']) {
      expect(readHostMessage(input)).toBeUndefined();
    }
  });
});

// Exercise the exact classic script embedded in the .NET assembly without a DOM dependency.
const bundle = readFileSync(new URL('../dist/runtime/bridge.js', import.meta.url), 'utf8');

function createBridge() {
  const postMessage = vi.fn<(text: string) => void>();
  const window = { chrome: { webview: { postMessage } }, get top() { return this; } };
  const context = {
    window, crypto, setTimeout, clearTimeout, TextEncoder, TextDecoder,
    SHARPITE_ALLOWED: true, SHARPITE_TRACE: false, SHARPITE_RAZOR: false,
  };
  runInNewContext(bundle, context, { contextCodeGeneration: { strings: false, wasm: false } });
  const bridge = context as typeof context & {
    __sharpite: { invoke(name: string, args: unknown[]): Promise<unknown> };
    __sharpiteReceive(text: unknown): void;
  };
  const result = bridge.__sharpite.invoke('greet', ['Ada']);
  const invocation = JSON.parse(postMessage.mock.lastCall![0]);
  const reply = { name: invocation.name, id: invocation.id, documentId: invocation.documentId, kind: 'reply' };
  return { receive: bridge.__sharpiteReceive, reply, result };
}

describe('bundled webview bridge', () => {
  it('retains the pending call until a valid reply matches the document, name and ID', async () => {
    const { receive, reply, result } = createBridge();
    receive('bad json');
    receive(JSON.stringify({ ...reply, data: 'bad', error: 42 }));
    receive(JSON.stringify({ ...reply, data: 'bad', name: 'other' }));
    receive(JSON.stringify({ ...reply, data: 'bad', documentId: 'old' }));
    receive(JSON.stringify({ ...reply, data: 'bad', id: 2 }));
    receive(JSON.stringify({ ...reply, data: 'Hello, Ada!' }));
    await expect(result).resolves.toBe('Hello, Ada!');
  });

  it('rejects a matching error reply', async () => {
    const { receive, reply, result } = createBridge();
    receive(JSON.stringify({ ...reply, error: 'forbidden' }));
    await expect(result).rejects.toThrow('forbidden');
  });
});
