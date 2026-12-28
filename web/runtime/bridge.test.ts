import { readFileSync } from 'node:fs';
import { runInNewContext } from 'node:vm';
import { describe, expect, it, vi } from 'vitest';
import { readHostMessage } from './protocol.ts';
import type { FileDropTarget } from './file-drop.ts';

const call = { documentId: 'document-1', name: 'greet', id: 1 };

describe('TypeBox host protocol', () => {
  it.each([
    { ...call, kind: 'reply', data: null },
    { ...call, kind: 'reply', error: 'forbidden' },
    { ...call, kind: 'stream-item', sequence: 1, data: null },
    { ...call, kind: 'reply', binary: 'asset', data: 'a'.repeat(32) },
    { ...call, kind: 'request', data: { query: 'hello' } },
    { ...call, kind: 'event', id: 0, data: [1, 2] },
    { ...call, kind: 'razor', id: 0, name: '', data: 'ipc' },
    { ...call, kind: 'navigate', id: 0, name: '', data: '/settings' },
    { ...call, kind: 'maximize-hover', id: 0, name: 'enter' },
    { ...call, kind: 'window-controls', id: 0, name: '', data: true },
  ])('accepts a valid $kind envelope', message => {
    expect(readHostMessage(JSON.stringify(message))).toEqual(message);
  });

  it.each([
    { ...call, kind: 'reply' },
    { ...call, kind: 'reply', error: 42 },
    { ...call, kind: 'reply', error: 'failed', data: 'ambiguous' },
    { ...call, kind: 'reply', error: 'binding_error' },
    { ...call, kind: 'reply', error: 'binding_error', data: { type: 'MissingFiles', code: 'missing', message: 'Bad' } },
    { ...call, kind: 'reply', error: 'binding_error', data: { type: 'MissingFiles', message: 'Bad' } },
    { ...call, kind: 'reply', error: 'binding_error', data: { type: 'MissingFiles', code: 'bad', message: 'Bad', stack: 'private' } },
    { ...call, kind: 'reply', id: '1', data: true },
    { ...call, kind: 'stream-item', data: 'missing sequence' },
    { ...call, kind: 'stream-item', sequence: 0, data: 'invalid sequence' },
    { ...call, kind: 'reply', binary: 'asset', data: 'https://other.invalid/' },
    { ...call, kind: 'stream-item', sequence: 1, binary: 'asset', data: 4 },
    { ...call, kind: 'request', id: 0, data: {} },
    { ...call, kind: 'request', id: 1.5, data: {} },
    { ...call, kind: 'request', id: Number.MAX_SAFE_INTEGER + 1, data: {} },
    { ...call, kind: 'event', id: 0, name: '', data: 1 },
    { ...call, kind: 'event', id: 0, documentId: '', data: 1 },
    { ...call, kind: 'navigate', name: '', id: 0, data: 1 },
    { ...call, kind: 'razor', name: '', id: 0, data: {} },
    { ...call, kind: 'maximize-hover', id: 0, name: 'click' },
    { ...call, kind: 'window-controls', id: 0, name: '', data: 'true' },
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

describe('WebView2 browser file drops', () => {
  class FileInput { readonly type = 'file'; }

  function setup({ enabled = true, allowed = true, topFrame = true, supported = true, chromium = false } = {}) {
    const listeners = new Map<string, (event: DragEvent) => void>();
    const postMessage = vi.fn<(text: string) => void>();
    const postFiles = vi.fn<(text: string, files: File[]) => void>();
    const window = {
      get top(): object { return topFrame ? this : {}; },
      chrome: { webview: { postMessage, postMessageWithAdditionalObjects: supported ? postFiles : undefined } },
      __sharpitePost: chromium ? postMessage : undefined,
      addEventListener(name: string, handler: (event: DragEvent) => void) { listeners.set(name, handler); },
    };
    runInNewContext(bundle, {
      window, crypto, File, HTMLInputElement: FileInput, TextEncoder, TextDecoder,
      addEventListener() {},
      SHARPITE_BROWSER_FILE_DROPS: enabled, SHARPITE_ALLOWED: allowed, SHARPITE_TRACE: false,
      SHARPITE_RAZOR: false, SHARPITE_BORDERLESS: false, SHARPITE_WINDOW_CONTROLS: false,
      SHARPITE_RAW_UPLOAD: false, SHARPITE_MESSAGE_PORT: false,
    }, { contextCodeGeneration: { strings: false, wasm: false } });
    const dispatch = (name: string, { isTrusted = true, types = ['Files'], files = [] as unknown[],
      path = [] as unknown[], defaultPrevented = false } = {}) => {
      const preventDefault = vi.fn();
      const item = vi.fn((index: number) => files[index] ?? null);
      const readFiles = vi.fn(() => ({ length: files.length, item }));
      listeners.get(name)?.({
        isTrusted, defaultPrevented, preventDefault, composedPath: () => path,
        dataTransfer: { types, get files() { return readFiles(); } },
      } as unknown as DragEvent);
      return { preventDefault, readFiles, item };
    };
    return { listeners, postMessage, postFiles, dispatch };
  }

  it('uses the authorized document envelope and forwards original files only at drop', () => {
    const { dispatch, postMessage, postFiles } = setup();
    const file = new File(['report'], 'report.txt');
    const over = dispatch('dragover', { files: [file] });
    expect(over.preventDefault).toHaveBeenCalledOnce();
    expect(over.readFiles).not.toHaveBeenCalled();
    expect(postFiles).not.toHaveBeenCalled();
    const drop = dispatch('drop', { files: [file] });
    expect(drop.preventDefault).toHaveBeenCalledOnce();
    expect(postFiles).toHaveBeenCalledOnce();
    const [message, payload] = postFiles.mock.calls[0];
    expect(postFiles.mock.contexts[0]).toMatchObject({ postMessage });
    expect(message).toMatch(/^sharpite:file-drop:/);
    expect(JSON.parse(message.slice('sharpite:file-drop:'.length))).toEqual({
      kind: 'file-drop', name: '', id: 0, documentId: JSON.parse(postMessage.mock.calls[0][0]).documentId,
      secret: '%%secret%%',
    });
    expect(payload).toHaveLength(1);
    expect(payload[0]).toBe(file);
  });

  it('preserves synthetic, page-originated, ordinary text, and file input drops', () => {
    const { dispatch, postFiles } = setup();
    const files = [new File(['report'], 'report.txt')];
    const assertUntouched = (event: ReturnType<typeof dispatch>) => {
      expect(event.preventDefault).not.toHaveBeenCalled();
      expect(event.readFiles).not.toHaveBeenCalled();
    };
    assertUntouched(dispatch('dragover', { isTrusted: false, files }));
    assertUntouched(dispatch('drop', { isTrusted: false, files }));
    assertUntouched(dispatch('drop', { types: ['text/plain'] }));
    assertUntouched(dispatch('drop', { files, path: [{}, new FileInput()] }));
    dispatch('dragstart');
    dispatch('dragend', { isTrusted: false });
    assertUntouched(dispatch('dragover', { files }));
    assertUntouched(dispatch('drop', { files }));
    expect(postFiles).not.toHaveBeenCalled();
    dispatch('dragstart', { defaultPrevented: true });
    expect(dispatch('drop', { files }).preventDefault).toHaveBeenCalledOnce();
    expect(postFiles).toHaveBeenCalledOnce();
  });

  it.each([{ supported: false }, { enabled: false }, { allowed: false }, { topFrame: false }, { chromium: true }])(
    'does not install browser drop listeners in an unsupported or untrusted window (%j)', options => {
      expect(setup(options).listeners.size).toBe(0);
    });

  it('bounds the collection and rejects non-Files or unsupported transfers', () => {
    const { dispatch, postFiles } = setup();
    const file = new File(['report'], 'report.txt');
    const excess = dispatch('drop', { files: Array(65).fill(file) });
    expect(excess.item).not.toHaveBeenCalled();
    dispatch('drop', { files: ['C:\\report.txt'] });
    expect(postFiles).not.toHaveBeenCalled();
    postFiles.mockImplementation(() => { throw new Error('Unsupported additional object'); });
    expect(() => dispatch('drop', { files: Array(64).fill(file) })).not.toThrow();
    expect(postFiles).toHaveBeenCalledOnce();
  });
});

function createBridge(razor = false, uploads = false, document?: object) {
  const postMessage = vi.fn<(text: string) => void>();
  const fetchBinary = vi.fn<typeof fetch>();
  const window = { chrome: { webview: { postMessage } }, get top() { return this; } };
  const reload = vi.fn();
  let pageShow!: (event: { persisted: boolean }) => void;
  const context = {
    window, document, crypto, setTimeout, clearTimeout, TextEncoder, TextDecoder, URL, AbortController, DOMException, atob, btoa,
    ArrayBuffer, Uint8Array, fetch: fetchBinary,
    addEventListener(name: string, handler: typeof pageShow) { if (name === 'pageshow') pageShow = handler; },
    location: { reload, href: 'https://sharpite.localhost/index.html' },
    SHARPITE_ALLOWED: true, SHARPITE_TRACE: false, SHARPITE_RAZOR: razor, SHARPITE_BORDERLESS: false,
    SHARPITE_RAW_UPLOAD: uploads, SHARPITE_MESSAGE_PORT: false, SHARPITE_WINDOW_CONTROLS: false,
  };
  runInNewContext(bundle, context, { contextCodeGeneration: { strings: false, wasm: false } });
  const bridge = context as typeof context & {
    __sharpite: {
      invoke(name: string, args: unknown[], binaryIndex?: number, signal?: AbortSignal): Promise<unknown>;
      stream(name: string, args: unknown[], rethrow?: (error: unknown) => never, binaryIndex?: number): AsyncIterableIterator<unknown, void>;
      isBindingError(error: unknown): boolean;
      on(name: string, handler: () => void): () => void;
      once(name: string, handler: (data: unknown) => void): () => void;
      handle(name: string, handler: () => unknown): () => void;
      fileDropTarget(handler: (drop: FileDropTarget) => void): () => void;
    };
    __sharpiteReceive(text: unknown): void;
  };
  const result = bridge.__sharpite.invoke('greet', ['Ada']);
  const invocation = JSON.parse(postMessage.mock.lastCall![0]);
  const reply = { name: invocation.name, id: invocation.id, documentId: invocation.documentId, kind: 'reply' };
  return { receive: bridge.__sharpiteReceive, client: bridge.__sharpite, reply, result, postMessage, pageShow, reload, fetchBinary };
}

it('subscribes DOM drop zones to the native file drag channel', async () => {
  const hover = new Set<string>();
  const target = {
    id: 'assets', classList: ['gallery'],
    setAttribute: (name: string) => hover.add(name),
    removeAttribute: (name: string) => hover.delete(name),
  };
  const document = { defaultView: { devicePixelRatio: 2 }, elementFromPoint: () => ({ closest: () => target }) };
  const { client, postMessage, receive, reply, result } = createBridge(false, false, document);
  receive(JSON.stringify({ ...reply, data: null }));
  await result;
  const listener = vi.fn();
  const stop = client.fileDropTarget(listener);
  const name = 'desktop:files.dragChanged';
  expect(JSON.parse(postMessage.mock.lastCall![0])).toMatchObject({ kind: 'subscribe', name });
  const event = { documentId: reply.documentId, id: 0, kind: 'event', name };
  receive(JSON.stringify({ ...event, data: { phase: 'enter', x: 8, y: 10, paths: ['asset.png'] } }));
  expect(hover.has('data-file-drop-hover')).toBe(true);
  receive(JSON.stringify({ ...event, data: { phase: 'drop', x: 8, y: 10, paths: ['asset.png', 'asset.svg'] } }));
  expect(listener).toHaveBeenCalledExactlyOnceWith({
    x: 4, y: 5, paths: ['asset.png', 'asset.svg'], target: { id: 'assets', classes: ['gallery'] },
  });
  expect(hover.size).toBe(0);
  stop();
  expect(JSON.parse(postMessage.mock.lastCall![0])).toMatchObject({ kind: 'unsubscribe', name });
});

it('queues startup calls until the native main-frame port is transferred', async () => {
  const postMessage = vi.fn<(text: string) => void>();
  const start = vi.fn();
  const reload = vi.fn();
  let connect: ((event: object) => void) | undefined;
  let receive!: (event: { data: string }) => void;
  let pageShow!: (event: { persisted: boolean }) => void;
  const port = { postMessage, start, addEventListener(_: string, handler: typeof receive) { receive = handler; } };
  const window = {
    get top() { return this; },
    addEventListener(_: string, handler: typeof connect) { connect = handler; },
    removeEventListener(_: string, handler: typeof connect) { if (connect === handler) connect = undefined; }
  };
  const context = {
    window, crypto, setTimeout, clearTimeout, Uint32Array, TextEncoder, TextDecoder, location: { reload },
    addEventListener(name: string, handler: typeof pageShow) { if (name === 'pageshow') pageShow = handler; },
    SHARPITE_ALLOWED: true, SHARPITE_TRACE: false, SHARPITE_RAZOR: false, SHARPITE_BORDERLESS: false,
    SHARPITE_RAW_UPLOAD: false, SHARPITE_MESSAGE_PORT: true, SHARPITE_WINDOW_CONTROLS: false,
  };
  runInNewContext(bundle, context, { contextCodeGeneration: { strings: false, wasm: false } });
  const bridge = context as typeof context & {
    __sharpite: { invoke(name: string, args: unknown[]): Promise<unknown> };
  };
  const result = bridge.__sharpite.invoke('greet', ['Ada']);
  const transfer = { isTrusted: true, data: 'sharpite:port:%%secret%%', ports: [port] };
  connect!({ ...transfer, isTrusted: false });
  connect!({ ...transfer, data: 'sharpite:port:other' });
  connect!({ ...transfer, ports: [] });
  expect(postMessage).not.toHaveBeenCalled();
  connect!(transfer);
  expect(connect).toBeUndefined();
  expect(start).toHaveBeenCalledOnce();
  const [hello, invocation] = postMessage.mock.calls.map(([text]) => JSON.parse(text));
  expect(hello).toMatchObject({ kind: 'hello', documentId: invocation.documentId });
  expect(invocation).toMatchObject({ kind: 'invoke', name: 'greet', data: ['Ada'] });
  expect(bridge).not.toHaveProperty('__sharpiteReceive');
  receive({ data: JSON.stringify({
    kind: 'reply', name: invocation.name, id: invocation.id, documentId: invocation.documentId, data: 'Hello, Ada'
  }) });
  await expect(result).resolves.toBe('Hello, Ada');
  pageShow({ persisted: true });
  expect(reload).toHaveBeenCalledOnce();
});

it('distinguishes skipped parameters from explicit nulls on the wire', async () => {
  const { client, postMessage, receive, reply, result } = createBridge();
  receive(JSON.stringify({ ...reply, data: 'hello' }));
  await result;
  for (const [args, omitted] of [
    [['id'], undefined],
    [['id', null], undefined],
    [['id', undefined], '01'],
    [['id', undefined, false], '010'],
  ] as const) {
    const pending = client.invoke('launch', [...args]);
    const message = JSON.parse(postMessage.mock.lastCall![0]);
    expect(message.omitted).toBe(omitted);
    expect(message.data).toEqual(JSON.parse(JSON.stringify(args)));
    receive(JSON.stringify({ ...reply, name: 'launch', id: message.id, data: true }));
    await expect(pending).resolves.toBe(true);
  }
});

it('keeps an update download active beyond the ordinary deadline and cancels it on abort', async () => {
  vi.useFakeTimers();
  try {
    const { client, postMessage, receive, reply, result } = createBridge();
    receive(JSON.stringify({ ...reply, data: 'hello' }));
    await result;
    postMessage.mockClear();
    const controller = new AbortController();
    const route = 'desktop:updater.download';
    const pending = client.invoke(route, ['release'], undefined, controller.signal);
    const invocation = JSON.parse(postMessage.mock.lastCall![0]);
    await vi.advanceTimersByTimeAsync(60_000);
    expect(postMessage).toHaveBeenCalledTimes(1);
    controller.abort();
    await expect(pending).rejects.toMatchObject({ name: 'AbortError' });
    expect(JSON.parse(postMessage.mock.lastCall![0])).toMatchObject({
      kind: 'cancel', name: route, id: invocation.id,
    });
    await expect(client.invoke(route, ['release'], undefined, controller.signal))
      .rejects.toMatchObject({ name: 'AbortError' });
    expect(postMessage).toHaveBeenCalledTimes(2);
  } finally {
    vi.useRealTimers();
  }
});

it('pulls stream items lazily and ignores other documents, routes and sequence numbers', async () => {
  const { client, postMessage, receive, reply, result } = createBridge();
  receive(JSON.stringify({ ...reply, data: 'hello' }));
  await result;
  postMessage.mockClear();
  const stream = client.stream('read', [undefined, null]);
  expect(postMessage).not.toHaveBeenCalled();
  const first = stream.next();
  const start = JSON.parse(postMessage.mock.lastCall![0]);
  expect(start).toMatchObject({ kind: 'stream', name: 'read', data: [null, null], omitted: '10' });
  await expect(stream.next()).rejects.toThrow('stream_busy');
  expect(postMessage).toHaveBeenCalledTimes(1);
  const route = { documentId: start.documentId, name: start.name, id: start.id };
  const item = { ...route, kind: 'stream-item', sequence: 1, data: null };
  for (const other of [{ documentId: 'stale' }, { name: 'other' }, { id: start.id + 1 }, { sequence: 2 }]) {
    receive(JSON.stringify({ ...item, ...other, data: 'unexpected' }));
  }
  receive(JSON.stringify(item));
  await expect(first).resolves.toEqual({ done: false, value: null });
  expect(postMessage).toHaveBeenCalledTimes(1);
  const second = stream.next();
  expect(JSON.parse(postMessage.mock.lastCall![0])).toMatchObject({ ...route, kind: 'stream-next', sequence: 2 });
  receive(JSON.stringify(item));
  receive(JSON.stringify({ ...item, sequence: 2, data: 'second' }));
  await expect(second).resolves.toEqual({ done: false, value: 'second' });
  const end = stream.next();
  receive(JSON.stringify({ ...route, kind: 'reply', data: null }));
  await expect(end).resolves.toEqual({ done: true, value: undefined });
  await expect(stream.next()).resolves.toEqual({ done: true, value: undefined });
  expect(postMessage).toHaveBeenCalledTimes(3);
});

it('settles an outstanding stream read immediately when iteration is cancelled', async () => {
  const { client, postMessage, receive, reply, result } = createBridge();
  receive(JSON.stringify({ ...reply, data: 'hello' }));
  await result;
  const stream = client.stream('read', []);
  const first = stream.next();
  const { documentId, name, id } = JSON.parse(postMessage.mock.lastCall![0]);
  const route = { documentId, name, id };
  await expect(stream.return!()).resolves.toEqual({ done: true, value: undefined });
  expect(JSON.parse(postMessage.mock.lastCall![0])).toMatchObject({ ...route, kind: 'cancel' });
  receive(JSON.stringify({ ...route, kind: 'stream-item', sequence: 1, data: 'late' }));
  await expect(first).resolves.toEqual({ done: true, value: undefined });
  await expect(stream.next()).resolves.toEqual({ done: true, value: undefined });
});

it('reports stream errors received while idle and retires iterators on page restoration', async () => {
  const { client, postMessage, receive, reply, result, pageShow } = createBridge();
  receive(JSON.stringify({ ...reply, data: 'hello' }));
  await result;
  const stream = client.stream('read', []);
  const pending = stream.next();
  const { documentId, name, id } = JSON.parse(postMessage.mock.lastCall![0]);
  const route = { documentId, name, id };
  receive(JSON.stringify({ ...route, kind: 'stream-item', sequence: 1, data: 'first' }));
  await expect(pending).resolves.toEqual({ done: false, value: 'first' });
  receive(JSON.stringify({ ...route, kind: 'reply', error: 'cancelled' }));
  await expect(stream.next()).rejects.toThrow('cancelled');
  await expect(stream.next()).resolves.toEqual({ done: true, value: undefined });

  const running = client.stream('read', []).next();
  const unopened = client.stream('read', []);
  pageShow({ persisted: true });
  await expect(running).rejects.toThrow('document_replaced');
  await expect(unopened.next()).rejects.toThrow('document_replaced');
});

it('sends one cancellation when a stream item exceeds the read deadline', async () => {
  vi.useFakeTimers();
  try {
    const { client, postMessage, receive, reply, result } = createBridge();
    receive(JSON.stringify({ ...reply, data: 'hello' }));
    await result;
    const stream = client.stream('read', []);
    const read = expect(stream.next()).rejects.toThrow('timeout');
    const { name, id, documentId } = JSON.parse(postMessage.mock.lastCall![0]);
    await vi.advanceTimersByTimeAsync(30_000);
    await read;
    expect(JSON.parse(postMessage.mock.lastCall![0])).toMatchObject({ name, id, documentId, kind: 'cancel' });
    const posts = postMessage.mock.calls.length;
    await stream.return!();
    expect(postMessage).toHaveBeenCalledTimes(posts);
  } finally { vi.useRealTimers(); }
});

it.each(['desktop:shortcuts.register', 'desktop:shortcuts.registerMany'])(
  'waits for portal consent at %s and forwards an explicit abort', async (name) => {
    vi.useFakeTimers();
    try {
      const { client, postMessage, receive, reply, result } = createBridge();
      receive(JSON.stringify({ ...reply, data: 'hello' }));
      await result;
      const controller = new AbortController();
      const args = name.endsWith('Many') ? [['Ctrl+F18']] : ['Ctrl+F18'];
      const registration = client.invoke(name, args, undefined, controller.signal);
      const rejection = expect(registration).rejects.toMatchObject({ name: 'AbortError' });
      const call = JSON.parse(postMessage.mock.lastCall![0]);
      await vi.advanceTimersByTimeAsync(31_000);
      expect(JSON.parse(postMessage.mock.lastCall![0])).toEqual(call);
      controller.abort();
      await rejection;
      expect(JSON.parse(postMessage.mock.lastCall![0])).toMatchObject({
        kind: 'cancel', name, id: call.id, documentId: call.documentId
      });
    } finally { vi.useRealTimers(); }
  });

it('waits for profile clearing beyond the ordinary bridge deadline', async () => {
  vi.useFakeTimers();
  try {
    const { client, postMessage, receive, reply, result } = createBridge();
    receive(JSON.stringify({ ...reply, data: 'hello' }));
    await result;
    const clearing = client.invoke('desktop:storage.clearAll', []);
    const call = JSON.parse(postMessage.mock.lastCall![0]);
    await vi.advanceTimersByTimeAsync(31_000);
    expect(JSON.parse(postMessage.mock.lastCall![0])).toEqual(call);
    receive(JSON.stringify({ ...reply, name: call.name, id: call.id, data: null }));
    await expect(clearing).resolves.toBeNull();
  } finally { vi.useRealTimers(); }
});

it('counts active streams and unary calls against the same document limit', async () => {
  const { client, postMessage, receive, reply, result } = createBridge();
  const streams = Array.from({ length: 255 }, () => client.stream('read', []));
  const reads = streams.map(stream => stream.next());
  const overflow = client.stream('overflow', []);
  await expect(overflow.next()).rejects.toThrow('too_many_calls');
  await expect(client.invoke('overflow', [])).rejects.toThrow('too_many_calls');
  expect(JSON.parse(postMessage.mock.lastCall![0]).name).toBe('read');
  receive(JSON.stringify({ ...reply, data: 'hello' }));
  await result;
  const recovered = overflow.next();
  expect(JSON.parse(postMessage.mock.lastCall![0]).name).toBe('overflow');
  await overflow.return!();
  await recovered;
  await Promise.all(streams.map(stream => stream.return!()));
  await Promise.all(reads);
});

it('fetches a binary reply only from the calling document’s private asset origin', async () => {
  const { receive, reply, result, fetchBinary } = createBridge();
  const bytes = new Uint8Array([0, 7, 128, 255]);
  fetchBinary.mockResolvedValue(new Response(bytes, { headers: { 'Content-Type': 'application/octet-stream' } }));
  const ticket = 'e'.repeat(32);
  receive(JSON.stringify({ ...reply, binary: 'asset', data: 'https://other.invalid/' }));
  expect(fetchBinary).not.toHaveBeenCalled();
  receive(JSON.stringify({ ...reply, binary: 'asset', data: ticket }));
  receive(JSON.stringify({ ...reply, binary: 'asset', data: ticket }));
  expect(new Uint8Array(await result as ArrayBuffer)).toEqual(bytes);
  expect(fetchBinary).toHaveBeenCalledTimes(1);
  expect(fetchBinary.mock.calls[0][0].toString()).toBe(`https://sharpite.localhost/_sharpite/binary/${ticket}`);
  expect(fetchBinary.mock.calls[0][1]).toMatchObject({ cache: 'no-store', credentials: 'omit', redirect: 'error' });
});

it('decodes an inline binary reply without fetching an asset', async () => {
  const { receive, reply, result, fetchBinary } = createBridge();
  receive(JSON.stringify({ ...reply, binary: 'base64', data: 'AAeA/w==' }));
  expect(Array.from(new Uint8Array(await result as ArrayBuffer))).toEqual([0, 7, 128, 255]);
  expect(fetchBinary).not.toHaveBeenCalled();
});

it('waits for the host to admit a raw upload and sends only the selected byte view', async () => {
  const { client, receive, reply, result, postMessage, fetchBinary } = createBridge(false, true);
  receive(JSON.stringify({ ...reply, data: 'hello' }));
  await result;
  fetchBinary.mockResolvedValue(new Response(null));
  const bytes = new Uint8Array([99, 0, 7, 128, 255, 99]);
  const invocation = client.invoke('echo', ['prefix', bytes.subarray(1, -1), undefined], 1);
  const request = JSON.parse(postMessage.mock.lastCall![0]);
  expect(request).toMatchObject({ kind: 'invoke', data: ['prefix', null, null], omitted: '001', binary: 'upload', binaryLength: 4 });
  bytes.fill(0);
  const { id, name, documentId } = request;
  const ticket = 'e'.repeat(32);
  const admission = { kind: 'upload', id, name, documentId, data: ticket };
  receive(JSON.stringify({ ...admission, documentId: 'stale' }));
  receive(JSON.stringify({ ...admission, data: 'https://other.invalid/' }));
  expect(fetchBinary).not.toHaveBeenCalled();
  receive(JSON.stringify(admission));
  receive(JSON.stringify(admission));
  expect(fetchBinary).toHaveBeenCalledTimes(1);
  expect(fetchBinary.mock.calls[0][0].toString()).toBe(`https://sharpite.localhost/_sharpite/upload/${ticket}`);
  expect(fetchBinary.mock.calls[0][1]).toMatchObject({
    method: 'POST', credentials: 'omit', redirect: 'error', body: new Uint8Array([0, 7, 128, 255]),
  });
  receive(JSON.stringify({ kind: 'reply', id, name, documentId, data: 'ok' }));
  await expect(invocation).resolves.toBe('ok');
});

it('uses inline bytes and enforces the fallback size before it sends a call', async () => {
  const { client, receive, reply, result, postMessage, fetchBinary } = createBridge();
  receive(JSON.stringify({ ...reply, data: 'hello' }));
  await result;
  await expect(client.invoke('echo', [new Uint8Array(512 * 1024 + 1)], 0)).rejects.toThrow('binary_limit');
  const invocation = client.invoke('echo', [new Uint8Array([0, 7, 128, 255])], 0);
  const { id, name, documentId, binary, binaryLength, data } = JSON.parse(postMessage.mock.lastCall![0]);
  expect({ binary, binaryLength, data }).toEqual({ binary: 'base64', binaryLength: 4, data: ['AAeA/w=='] });
  receive(JSON.stringify({ kind: 'reply', id, name, documentId, data: 'ok' }));
  await expect(invocation).resolves.toBe('ok');
  expect(fetchBinary).not.toHaveBeenCalled();
});

it('aborts an in-flight binary fetch when the stream is cancelled', async () => {
  const { client, receive, reply, result, fetchBinary, postMessage } = createBridge();
  receive(JSON.stringify({ ...reply, data: 'hello' }));
  await result;
  fetchBinary.mockImplementation((_url, options) => new Promise((_, reject) => {
    options?.signal?.addEventListener('abort', () => reject(new Error('aborted')), { once: true });
  }));
  const iterator = client.stream('chunks', []);
  const read = iterator.next();
  const { documentId, id, name } = JSON.parse(postMessage.mock.lastCall![0]);
  const item = { documentId, id, name, kind: 'stream-item', sequence: 1, binary: 'asset', data: 'a'.repeat(32) };
  receive(JSON.stringify(item));
  receive(JSON.stringify(item));
  expect(fetchBinary).toHaveBeenCalledTimes(1);
  expect(fetchBinary.mock.calls[0][1]?.signal?.aborted).toBe(false);
  await iterator.return!();
  await expect(read).resolves.toEqual({ done: true, value: undefined });
  expect(fetchBinary.mock.calls[0][1]?.signal?.aborted).toBe(true);
});

describe('Chromium transport', () => {
  function load(allowed: boolean, main: boolean) {
    const post = vi.fn<(text: string) => void>();
    const navigation = new EventTarget();
    const window = { __sharpitePost: post, navigation, get top(): object { return main ? this : {}; } };
    const context = {
      window, crypto, setTimeout, clearTimeout, TextEncoder, TextDecoder, addEventListener: vi.fn(),
      SHARPITE_ALLOWED: allowed, SHARPITE_TRACE: false, SHARPITE_RAZOR: false, SHARPITE_BORDERLESS: false, SHARPITE_WINDOW_CONTROLS: false,
      SHARPITE_MESSAGE_PORT: false
    };
    runInNewContext(bundle, context, { contextCodeGeneration: { strings: false, wasm: false } });
    return { context, post, navigation };
  }

  it.each([[false, true], [true, false]])('skips an ungranted origin or child frame', (allowed, main) => {
    const { context, post } = load(allowed, main);
    expect(post).not.toHaveBeenCalled();
    expect(context).not.toHaveProperty('__sharpiteReceive');
  });

  it('uses the native function and protects the live document from non-network navigations', () => {
    const { post, navigation } = load(true, true);
    expect(JSON.parse(post.mock.calls[0][0]).kind).toBe('hello');
    const navigate = (url: string) => navigation.dispatchEvent(
      Object.assign(new Event('navigate', { cancelable: true }), { destination: { url } }));
    expect(navigate('about:blank')).toBe(false);
    expect(navigate('data:text/plain,blank')).toBe(false);
    expect(navigate('https://sharpite.localhost/?second')).toBe(true);
    expect(navigate('http://127.0.0.1:5182/')).toBe(true);
  });
});

describe('bridge failure recovery', () => {
  it('only treats a matching failure as a declared error', async () => {
    const { client, result, reply, receive, postMessage } = createBridge();
    const data = { type: 'Offline', code: 'offline', message: 'Try again', details: null };
    const failure = { ...reply, error: 'binding_error', data };
    receive(JSON.stringify({ ...failure, documentId: 'earlier' }));
    receive(JSON.stringify({ ...failure, name: 'other' }));
    receive(JSON.stringify({ ...failure, id: reply.id + 1 }));
    receive(JSON.stringify({ ...reply, data }));
    const value = await result;
    expect(value).toEqual(data);
    expect(client.isBindingError(value)).toBe(false);

    const next = client.invoke(reply.name, []);
    const { id } = JSON.parse(postMessage.mock.lastCall![0]);
    receive(JSON.stringify(failure));
    receive(JSON.stringify({ ...failure, id }));
    receive(JSON.stringify({ ...reply, id, data: false }));
    const error = await next.catch(reason => reason);
    expect(client.isBindingError(error)).toBe(true);
    expect(error).toMatchObject({ name: 'Offline', code: 'offline', details: null });
  });

  it('cancels a timed out call once and ignores its late reply', async () => {
    vi.useFakeTimers();
    try {
      const { result, reply, client, receive, postMessage } = createBridge();
      postMessage.mockClear();
      vi.advanceTimersByTime(29_999);
      expect(postMessage).not.toHaveBeenCalled();
      const timedOut = expect(result).rejects.toThrow('timeout');
      vi.advanceTimersByTime(1);
      await timedOut;
      expect(postMessage).toHaveBeenCalledOnce();
      expect(JSON.parse(postMessage.mock.lastCall![0])).toMatchObject({ ...reply, kind: 'cancel', data: null });

      const retry = client.invoke(reply.name, []);
      const { id } = JSON.parse(postMessage.mock.lastCall![0]);
      postMessage.mockClear();
      receive(JSON.stringify({ ...reply, data: 'late' }));
      receive(JSON.stringify({ ...reply, id, data: false }));
      await expect(retry).resolves.toBe(false);
      vi.advanceTimersByTime(60_000);
      expect(postMessage).not.toHaveBeenCalled();
    } finally { vi.useRealTimers(); }
  });
});

describe('bridge capacity and handlers', () => {
  it('releases pending slots after serialization, transport and host failures', async () => {
    vi.useFakeTimers();
    try {
      const { client, result, reply, postMessage, receive } = createBridge();
      postMessage.mockClear();
      const cycle: unknown[] = [];
      cycle.push(cycle);
      await expect(client.invoke('save', cycle)).rejects.toThrow(/circular/i);
      expect(postMessage).not.toHaveBeenCalled();
      postMessage.mockImplementationOnce(() => { throw new Error('disconnected'); });
      await expect(client.invoke('save', [])).rejects.toThrow('disconnected');
      postMessage.mockClear();

      // The first greeting is still pending. Exactly 255 more requests should fit.
      const pending = Array.from({ length: 255 }, () => client.invoke('save', []));
      await expect(client.invoke('overflow', [])).rejects.toThrow('too_many_calls');
      expect(postMessage).toHaveBeenCalledTimes(255);
      receive(JSON.stringify({ ...reply, error: 'call_failed' }));
      await expect(result).rejects.toThrow('call_failed');
      pending.push(client.invoke('save', []));
      expect(postMessage).toHaveBeenCalledTimes(256);
      const calls = postMessage.mock.calls.map(([text]) => JSON.parse(text));
      postMessage.mockClear();
      for (const [index, call] of calls.entries()) {
        receive(JSON.stringify({ ...reply, name: call.name, id: call.id, data: index }));
      }
      expect(await Promise.all(pending)).toEqual(calls.map((_, index) => index));
      vi.advanceTimersByTime(30_000);
      expect(postMessage).not.toHaveBeenCalled();
    } finally { vi.useRealTimers(); }
  });

  it('contains handler failures and accepts a replacement handler', async () => {
    const { client, result, reply, receive, postMessage } = createBridge();
    receive(JSON.stringify({ ...reply, data: null }));
    await result;
    const request = async (id: number, kind: string, data: unknown) => {
      postMessage.mockClear();
      receive(JSON.stringify({ ...reply, kind: 'request', id, data: null }));
      await new Promise(resolve => setImmediate(resolve));
      expect(postMessage).toHaveBeenCalledOnce();
      expect(JSON.parse(postMessage.mock.lastCall![0])).toMatchObject({ ...reply, id, kind, data });
    };
    await request(1, 'failure', 'no_handler');
    const remove = client.handle(reply.name, () => { throw new Error('private information'); });
    expect(() => client.handle(reply.name, () => 'duplicate')).toThrow('duplicate_handler');
    await request(2, 'failure', 'handler_failed');
    remove();
    const stop = client.handle(reply.name, async () => { throw new Error('private information'); });
    await request(3, 'failure', 'handler_failed');
    stop();
    client.handle(reply.name, () => false);
    remove();
    await request(4, 'result', false);
  });
});

describe('bundled webview bridge', () => {
  it('rejects with public details for a declared C# error', async () => {
    const { receive, reply, result, client } = createBridge();
    const data = { type: 'MissingFiles', code: 'missing', message: 'Choose a file.', details: ['one.zip'] };
    receive(JSON.stringify({ ...reply, error: 'binding_error', data }));
    await expect(result).rejects.toMatchObject({ name: data.type, code: data.code, message: data.message, details: data.details });
    expect(client.isBindingError(await result.catch(error => error))).toBe(true);
    expect(client.isBindingError(Object.assign(new Error(data.message), data, { name: data.type }))).toBe(false);
  });

  it('unsubscribes a one-shot handler before a reentrant event and supports early cancellation', async () => {
    const { client, receive, reply, result, postMessage } = createBridge();
    const fire = () => receive(JSON.stringify({ kind: 'event', name: 'pulse', id: 0, documentId: reply.documentId, data: 7 }));
    const cancelled = vi.fn();
    const first = vi.fn(() => fire());
    const off = client.once('pulse', first);
    client.once('pulse', cancelled)();
    fire();
    fire();
    off();
    expect(first).toHaveBeenCalledExactlyOnceWith(7);
    expect(cancelled).not.toHaveBeenCalled();
    const kinds = postMessage.mock.calls.map(([value]) => JSON.parse(value)).filter(m => m.name === 'pulse');
    expect(kinds.map(m => m.kind)).toEqual(['subscribe', 'unsubscribe']);
    receive(JSON.stringify({ ...reply, data: 'ok' }));
    await result;
  });

  it('keeps re-registered callbacks independent of a previous dispatch and unsubscribe', async () => {
    const { client, receive, reply, result } = createBridge();
    const fire = () => receive(JSON.stringify({ kind: 'event', name: 'pulse', id: 0, documentId: reply.documentId, data: 1 }));
    const callback = vi.fn();
    client.once('pulse', () => {
      stop();
      client.on('pulse', callback);
    });
    client.on('pulse', vi.fn());
    const stop = client.on('pulse', callback);
    fire();
    expect(callback).not.toHaveBeenCalled();
    stop();
    fire();
    expect(callback).toHaveBeenCalledExactlyOnceWith(1);
    receive(JSON.stringify({ ...reply, data: 'ok' }));
    await result;
  });

  it('starts newly registered listeners with the following event', async () => {
    const { client, receive, reply, result } = createBridge();
    const fire = () => receive(JSON.stringify({ kind: 'event', name: 'pulse', id: 0, documentId: reply.documentId, data: 1 }));
    const later = vi.fn();
    const off = client.on('pulse', () => client.on('pulse', later));
    fire();
    expect(later).not.toHaveBeenCalled();
    off();
    fire();
    expect(later).toHaveBeenCalledOnce();
    receive(JSON.stringify({ ...reply, data: 'ok' }));
    await result;
  });

  it('reports bounded local errors with a source position and excludes URL parameters', () => {
    const handlers = new Map<string, (event: unknown) => void>();
    const messages: { kind: string; data?: string }[] = [];
    const postMessage = (text: string) => messages.push(JSON.parse(text));
    const window = { chrome: { webview: { postMessage } }, get top() { return this; } };
    runInNewContext(bundle, {
      window, crypto, TextEncoder, TextDecoder, setTimeout, clearTimeout,
      addEventListener: (name: string, handler: (event: unknown) => void) => handlers.set(name, handler),
      SHARPITE_ALLOWED: true, SHARPITE_TRACE: true, SHARPITE_RAZOR: false, SHARPITE_BORDERLESS: false, SHARPITE_WINDOW_CONTROLS: false,
      SHARPITE_MESSAGE_PORT: false,
    });
    handlers.get('error')!({ filename: 'https://localhost/src/app.ts?query=private', lineno: 8, colno: 4, message: 'oops' });
    handlers.get('unhandledrejection')!({ reason: 'x'.repeat(5000) });
    const errors = messages.filter(message => message.kind === 'clientError');
    expect(errors[0]?.data).toEqual('app.ts(8,4): oops');
    expect(errors[1]?.data).toHaveLength(2048);
  });
  it('only enables custom title bar actions for opted-in windows and trusted input', () => {
    class Element {
      constructor(readonly control = "drag", readonly interactive = false) {}
      getAttribute() { return null; }
      hasAttribute() { return false; }
      matches(selector: string) { return selector.includes("button") && this.interactive; }
    }
    const listeners = new Map<string, (event: unknown) => void>();
    const messages: string[] = [];
    const postMessage = (text: string) => {
      const { kind, name } = JSON.parse(text);
      if (kind === 'window') messages.push(name);
    };
    const start = (borderless: boolean) => {
      const window = { chrome: { webview: { postMessage } }, get top() { return this; } };
      runInNewContext(bundle, {
        window, crypto, Element, TextEncoder, TextDecoder,
        getComputedStyle: (element: Element) => ({ getPropertyValue: () => element.control }),
        addEventListener: (name: string, handler: (event: unknown) => void) => listeners.set(name, handler),
        SHARPITE_ALLOWED: true, SHARPITE_TRACE: false, SHARPITE_RAZOR: false, SHARPITE_BORDERLESS: borderless,
        SHARPITE_MESSAGE_PORT: false, SHARPITE_WINDOW_CONTROLS: false,
      });
    };
    start(false);
    expect(listeners.has('mousedown')).toBe(false);
    expect(listeners.has('click')).toBe(false);
    start(true);
    const input = { target: new Element(), button: 0, isTrusted: true, preventDefault: vi.fn() };
    const down = listeners.get('mousedown')!;
    const click = listeners.get('click')!;
    down({ ...input, target: new Element("none", true) });
    down({ ...input, target: new Element("drag", true) });
    down({ ...input, target: new Element("no-drag") });
    down({ ...input, target: new Element('minimize') });
    down({ ...input, button: 2 });
    click({ ...input, target: new Element('close'), isTrusted: false });
    click({ ...input, target: new Element('quit') });
    expect(messages).toEqual([]);
    down(input);
    down({ ...input, detail: 2 });
    const actions = ['minimize', 'maximize', 'restore', 'toggle-maximize', 'close'];
    for (const action of actions) click({ ...input, target: new Element(action) });
    expect(messages).toEqual(['drag', 'toggle-maximize', ...actions]);
  });

  it('updates trusted custom window actions when the host changes the frame', () => {
    class Element {
      getAttribute() { return null; }
      hasAttribute() { return false; }
      matches() { return false; }
    }
    const listeners = new Map<string, (event?: unknown) => void>();
    const messages: { kind: string; name: string; documentId: string }[] = [];
    const decoration = vi.fn();
    const window = {
      webkit: { messageHandlers: { sharpite: { postMessage: (text: string) => messages.push(JSON.parse(text)) } } },
      get top() { return this; },
    };
    const context = {
      window, crypto, Element, TextEncoder, TextDecoder,
      document: { documentElement: { toggleAttribute: decoration }, createElement: () => ({}), querySelectorAll: () => [] },
      getComputedStyle: () => ({ getPropertyValue: () => 'drag' }),
      addEventListener: (name: string, handler: (event?: unknown) => void) => listeners.set(name, handler),
      SHARPITE_ALLOWED: true, SHARPITE_TRACE: false, SHARPITE_RAZOR: false, SHARPITE_BORDERLESS: false,
      SHARPITE_MESSAGE_PORT: false, SHARPITE_WINDOW_CONTROLS: true,
    };
    runInNewContext(bundle, context);
    const receive = (context as typeof context & { __sharpiteReceive: (text: string) => void }).__sharpiteReceive;
    const windowActions = () => messages.filter(message => message.kind === 'window').map(message => message.name);
    const documentId = messages.find(message => message.kind === 'hello')!.documentId;
    const frame = (data: boolean, id = documentId) => receive(JSON.stringify({ kind: 'window-controls', name: '', id: 0, documentId: id, data }));
    const down = listeners.get('mousedown')!;
    const input = { target: new Element(), button: 0, isTrusted: true, preventDefault: vi.fn() };
    listeners.get('DOMContentLoaded')!();
    down(input);
    frame(true, 'old-document');
    down(input);
    expect(windowActions()).toEqual([]);
    frame(true);
    down(input);
    frame(false);
    down(input);
    expect(windowActions()).toEqual(['drag']);
    expect(decoration.mock.calls).toEqual([
      ['data-sharpite-borderless', false], ['data-sharpite-borderless', true], ['data-sharpite-borderless', false],
    ]);
  });

  it('scales the Snap target, clears it under a modal and restores the current action', () => {
    const listeners = new Map<string, () => void>();
    const regions: unknown[] = [];
    const postMessage = (text: string) => {
      const { name, data } = JSON.parse(text);
      if (name === 'maximize-region') regions.push(data);
    };
    const window = { devicePixelRatio: 2, chrome: { webview: { postMessage } }, get top() { return this; } };
    const button = {
      isConnected: true, control: 'toggle-maximize',
      getAttribute: () => null, hasAttribute: () => false, matches: () => false, closest: () => null,
      setAttribute: vi.fn(), toggleAttribute: vi.fn(), removeAttribute: vi.fn(), querySelectorAll: () => [],
      contains: (element: unknown): boolean => element === button,
      getBoundingClientRect: () => ({ left: 15, top: 5, right: 65, bottom: 45, width: 50, height: 40 }),
    };
    let covered = false;
    runInNewContext(bundle, {
      window, crypto, TextEncoder, TextDecoder,
      document: {
        documentElement: button, createElement: () => ({}),
        elementFromPoint: () => covered ? {} : button,
      },
      getComputedStyle: () => ({ getPropertyValue: () => button.control }),
      addEventListener: (name: string, handler: () => void) => listeners.set(name, handler),
      requestAnimationFrame: (refresh: () => void) => refresh(),
      ResizeObserver: class { observe() {} unobserve() {} },
      MutationObserver: class { observe() {} },
      SHARPITE_ALLOWED: true, SHARPITE_TRACE: false, SHARPITE_RAZOR: false, SHARPITE_BORDERLESS: true,
      SHARPITE_MESSAGE_PORT: false, SHARPITE_WINDOW_CONTROLS: false,
    });
    listeners.get('DOMContentLoaded')!();
    listeners.get('scroll')!();
    covered = true;
    listeners.get('toggle')!();
    button.control = 'maximize';
    covered = false;
    listeners.get('toggle')!();
    button.isConnected = false;
    listeners.get('resize')!();
    const rectangle = { left: 30, top: 10, right: 130, bottom: 90 };
    expect(regions).toEqual([{ ...rectangle, toggle: true }, undefined, { ...rectangle, toggle: false }, undefined]);
  });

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

  it('lets people take longer than the ordinary call timeout in a native dialog', async () => {
    vi.useFakeTimers();
    try {
      const { receive, result, reply, client, postMessage } = createBridge();
      receive(JSON.stringify({ ...reply, data: true }));
      await result;
      const choice = client.invoke('desktop:dialogs.confirm', ['Editor', 'Close?']);
      const invocation = JSON.parse(postMessage.mock.lastCall![0]);
      postMessage.mockClear();
      vi.advanceTimersByTime(60_000);
      expect(postMessage).not.toHaveBeenCalled();
      receive(JSON.stringify({ ...reply, name: invocation.name, id: invocation.id, data: false }));
      await expect(choice).resolves.toBe(false);
    } finally { vi.useRealTimers(); }
  });

  it('reconnects a cached page and restores only active subscriptions', async () => {
    const { client, result, reply, pageShow, receive, postMessage } = createBridge();
    const handler = vi.fn();
    client.on('pulse', handler);
    client.on('removed', handler)();
    postMessage.mockClear();
    pageShow({ persisted: false });
    expect(postMessage).not.toHaveBeenCalled();
    pageShow({ persisted: true });
    await expect(result).rejects.toThrow('document_replaced');
    const messages = postMessage.mock.calls.map(([text]) => JSON.parse(text));
    expect(messages.map(m => [m.kind, m.name])).toEqual([['hello', ''], ['subscribe', 'pulse']]);
    const current = messages[0].documentId;
    expect(current).not.toBe(reply.documentId);
    expect(messages[1].documentId).toBe(current);
    const pulse = { kind: 'event', name: 'pulse', id: 0, data: 'active' };
    receive(JSON.stringify({ ...pulse, documentId: reply.documentId }));
    receive(JSON.stringify({ ...pulse, documentId: current }));
    expect(handler).toHaveBeenCalledExactlyOnceWith('active');
  });

  it('drops asynchronous results belonging to a previous session', async () => {
    const { client, receive, reply, result, pageShow, postMessage } = createBridge();
    let finish!: (value: string) => void;
    const work = new Promise<string>(resolve => { finish = resolve; });
    client.handle('read', () => work);
    receive(JSON.stringify({ ...reply, kind: 'request', name: 'read', data: null }));
    await Promise.resolve();
    pageShow({ persisted: true });
    await expect(result).rejects.toThrow('document_replaced');
    postMessage.mockClear();
    finish('old');
    await new Promise(resolve => setImmediate(resolve));
    expect(postMessage).not.toHaveBeenCalled();
  });

  it('reloads a cached Razor page so the component tree is rebuilt', async () => {
    const { pageShow, reload, receive, reply, result } = createBridge(true);
    receive(JSON.stringify({ ...reply, data: null }));
    await result;
    pageShow({ persisted: true });
    expect(reload).toHaveBeenCalledOnce();
  });
});
