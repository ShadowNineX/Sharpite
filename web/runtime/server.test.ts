import { readFileSync } from 'node:fs';
import { runInNewContext } from 'node:vm';
import { describe, expect, it, vi } from 'vitest';
import { createServerPipe } from './server.ts';

class MockSocket {
  static instances: MockSocket[] = [];
  readonly listeners = new Map<string, ((event: any) => void)[]>();
  readonly sent: string[] = [];
  readyState = 0;
  bufferedAmount = 0;
  constructor(readonly url: string) { MockSocket.instances.push(this); }
  addEventListener(name: string, handler: (event: any) => void) {
    const handlers = this.listeners.get(name) ?? [];
    handlers.push(handler);
    this.listeners.set(name, handlers);
  }
  send(text: string) { this.sent.push(text); }
  close() { this.readyState = 3; this.emit('close', {}); }
  emit(name: string, event: object) {
    for (const handler of this.listeners.get(name) ?? []) handler({ origin: new URL(this.url).origin, ...event });
  }
  open() { this.readyState = 1; this.emit('open', {}); }
}
function makeLifecycle() {
  const listeners = new Map<string, () => void>();
  return {
    listeners,
    addEventListener(name: string, fn: () => void) { listeners.set(name, fn); },
    removeEventListener(name: string, fn: () => void) { if (listeners.get(name) === fn) listeners.delete(name); },
  };
}
const socketType = MockSocket as unknown as typeof WebSocket;
const lifecycleType = (value: ReturnType<typeof makeLifecycle>) => value as unknown as Window;

describe('server WebSocket pipe', () => {
  it.each([['http:', 'ws:'], ['https:', 'wss:']])('connects to the same host over %s', (protocol, scheme) => {
    const lifecycle = makeLifecycle();
    createServerPipe({ protocol, host: 'example.test:8123' }, socketType, lifecycleType(lifecycle));
    const socket = MockSocket.instances.at(-1)!;
    expect(socket.url).toBe(`${scheme}//example.test:8123/_sharpite/socket`);
    socket.close();
  });

  it('queues startup messages in order and delivers only text frames', () => {
    const lifecycle = makeLifecycle();
    const pipe = createServerPipe({ protocol: 'https:', host: 'example.test' }, socketType, lifecycleType(lifecycle));
    const socket = MockSocket.instances.at(-1)!;
    const receive = vi.fn();
    pipe.addEventListener('message', receive);
    pipe.postMessage('hello');
    pipe.postMessage('invoke');
    expect(socket.sent).toEqual([]);
    socket.open();
    expect(socket.sent).toEqual(['hello', 'invoke']);
    socket.emit('message', { data: 'reply' });
    socket.emit('message', { origin: 'wss://other.example.test', data: 'ignored' });
    socket.emit('message', { data: new ArrayBuffer(1) });
    expect(receive).toHaveBeenCalledOnce();
    expect(receive.mock.calls[0][0].data).toBe('reply');
    socket.close();
  });

  it('bounds startup messages and clears the queue on disconnect', () => {
    const lifecycle = makeLifecycle();
    const pipe = createServerPipe({ protocol: 'http:', host: 'localhost' }, socketType, lifecycleType(lifecycle));
    const socket = MockSocket.instances.at(-1)!;
    for (let i = 0; i < 512; i++) pipe.postMessage('x');
    expect(() => pipe.postMessage('x')).toThrow('bridge_queue_full');
    expect(() => pipe.postMessage('x'.repeat(2_000_001))).toThrow('message_too_large');
    const closed = vi.fn();
    pipe.onDisconnect(closed);
    lifecycle.listeners.get('pagehide')!();
    expect(closed).toHaveBeenCalledOnce();
    expect(lifecycle.listeners.has('pagehide')).toBe(false);
    expect(() => pipe.postMessage('later')).toThrow('bridge_disconnected');
    socket.open();
    expect(socket.sent).toEqual([]);
  });

  it('enforces UTF-8 message and send buffer limits before and after the handshake', () => {
    const lifecycle = makeLifecycle();
    const pipe = createServerPipe({ protocol: 'https:', host: 'example.test' }, socketType, lifecycleType(lifecycle));
    const socket = MockSocket.instances.at(-1)!;
    expect(() => pipe.postMessage('🌍'.repeat(500_001))).toThrow('message_too_large');
    pipe.postMessage('🌍'.repeat(500_000));
    pipe.postMessage('🌍'.repeat(500_000));
    expect(() => pipe.postMessage('a')).toThrow('bridge_queue_full');
    socket.open();
    socket.bufferedAmount = 3_999_998;
    expect(() => pipe.postMessage('🌍')).toThrow('bridge_queue_full');
    socket.close();
  });

  it('bounds queued bytes and retires a failed socket', () => {
    const lifecycle = makeLifecycle();
    const pipe = createServerPipe({ protocol: 'https:', host: 'example.test' }, socketType, lifecycleType(lifecycle));
    const socket = MockSocket.instances.at(-1)!;
    pipe.postMessage('x'.repeat(2_000_000));
    pipe.postMessage('x'.repeat(2_000_000));
    expect(() => pipe.postMessage('x')).toThrow('bridge_queue_full');
    socket.emit('error', {});
    const closed = vi.fn();
    pipe.onDisconnect(closed);
    expect(closed).toHaveBeenCalledOnce();
    expect(() => pipe.postMessage('x')).toThrow('bridge_disconnected');
    expect(lifecycle.listeners.size).toBe(0);
  });

  it('rejects non-HTTP origins', () => {
    expect(() => createServerPipe({ protocol: 'file:', host: '' }, socketType, lifecycleType(makeLifecycle())))
      .toThrow('bridge_origin_unavailable');
  });
});

const bundle = readFileSync(new URL('../dist/runtime/bridge.js', import.meta.url), 'utf8');
function browserBridge(topFrame = true) {
  const lifecycle = makeLifecycle();
  const listeners = new Map<string, (event: any) => void>();
  const window = {
    ...lifecycle,
    get top(): object { return topFrame ? this : {}; },
    chrome: { webview: { postMessage: vi.fn() } },
  };
  const reload = vi.fn();
  const context = {
    window, WebSocket: socketType, crypto, setTimeout, clearTimeout, TextEncoder, TextDecoder,
    URL, AbortController, DOMException, ArrayBuffer, Uint8Array, atob, btoa,
    location: { protocol: 'https:', host: 'example.test', reload },
    addEventListener(name: string, handler: (event: any) => void) { listeners.set(name, handler); },
    SHARPITE_ALLOWED: true, SHARPITE_SERVER: true, SHARPITE_TRACE: false, SHARPITE_RAZOR: false,
    SHARPITE_BORDERLESS: true, SHARPITE_WINDOW_CONTROLS: true, SHARPITE_MESSAGE_PORT: false,
    SHARPITE_RAW_UPLOAD: false,
  };
  runInNewContext(bundle, context, { contextCodeGeneration: { strings: false, wasm: false } });
  return { context: context as typeof context & {
    __sharpite?: {
      invoke(name: string, args: unknown[]): Promise<unknown>;
      stream(name: string, args: unknown[]): AsyncIterableIterator<unknown>;
      on(name: string, handler: () => void): () => void;
      handle(name: string, handler: () => Promise<unknown>): () => void;
    };
    __sharpiteReceive?: unknown;
  }, lifecycle, listeners, reload };
}

it('runs only in the top frame, uses the socket and retires calls on disconnect', async () => {
  const before = MockSocket.instances.length;
  const child = browserBridge(false);
  expect(child.context.__sharpite).toBeUndefined();
  expect(MockSocket.instances.length).toBe(before);
  const { context, lifecycle, listeners, reload } = browserBridge();
  const socket = MockSocket.instances.at(-1)!;
  expect(context.__sharpiteReceive).toBeUndefined();
  expect(context.window.chrome.webview.postMessage).not.toHaveBeenCalled();
  const result = context.__sharpite!.invoke('greet', ['Ada']);
  socket.open();
  const [hello, invocation] = socket.sent.map(text => JSON.parse(text));
  expect(hello).toMatchObject({ kind: 'hello', documentId: invocation.documentId });
  socket.emit('message', { data: JSON.stringify({ kind: 'reply', name: invocation.name, id: invocation.id,
    documentId: invocation.documentId, data: 'Hello, Ada' }) });
  await expect(result).resolves.toBe('Hello, Ada');
  const pending = context.__sharpite!.invoke('wait', []);
  const unsubscribe = context.__sharpite!.on('changed', () => {});
  lifecycle.listeners.get('pagehide')!();
  expect(unsubscribe).not.toThrow();
  expect(() => context.__sharpite!.handle('question', async () => 1)).toThrow('bridge_disconnected');
  await expect(pending).rejects.toThrow('bridge_disconnected');
  await expect(context.__sharpite!.invoke('later', [])).rejects.toThrow('bridge_disconnected');
  listeners.get('pageshow')!({ persisted: true });
  expect(reload).toHaveBeenCalledOnce();
});

it('retires streams and does not send late handler replies after close', async () => {
  const { context } = browserBridge();
  const socket = MockSocket.instances.at(-1)!;
  socket.open();
  const client = context.__sharpite!;
  let resolve!: (value: string) => void;
  client.handle('question', () => new Promise<string>(done => { resolve = done; }));
  const stream = client.stream('updates', []).next();
  const hello = JSON.parse(socket.sent[0]);
  socket.emit('message', { data: JSON.stringify({ kind: 'request', name: 'question', id: 20,
    documentId: hello.documentId, data: null }) });
  await Promise.resolve();
  const sent = socket.sent.length;
  socket.close();
  await expect(stream).rejects.toThrow('bridge_disconnected');
  resolve('late');
  await Promise.resolve();
  await Promise.resolve();
  expect(socket.sent).toHaveLength(sent);
});
