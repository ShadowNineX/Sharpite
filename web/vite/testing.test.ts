import { afterEach, expect, it, vi } from 'vitest';
import { bindingError, mockSharpite, type MockHost, type MockOptions } from './testing.ts';

type Callback = (value: unknown) => unknown;
interface Client {
  invoke(name: string, args: unknown[], binaryIndex?: number, signal?: AbortSignal): Promise<unknown>;
  stream(name: string, args: unknown[], rethrow?: (error: unknown) => never): AsyncIterableIterator<unknown>;
  isBindingError(error: unknown): boolean;
  httpFetch(url: string): Promise<Response>;
  imageFromBytes(data: ArrayBuffer | ArrayBufferView): Promise<unknown>;
  imageFromFile(root: string, path: string): Promise<unknown>;
  imageFromRgba(width: number, height: number, rgba: ArrayBuffer | ArrayBufferView):
    { width: number; height: number; rgba: ArrayBuffer };
  on(name: string, callback: Callback): () => void;
  once(name: string, callback: Callback): () => void;
  handle(name: string, callback: Callback): () => void;
}

let host: MockHost | undefined;
function setup(options?: MockOptions) {
  host = mockSharpite(options);
  return (globalThis as typeof globalThis & { __sharpite: Client }).__sharpite;
}

afterEach(() => {
  host?.dispose();
  host = undefined;
  vi.unstubAllGlobals();
});

it('preserves positional arguments, byte input and the high-level desktop operation', async () => {
  const invoke = vi.fn(({ name }) => name);
  const client = setup({ invoke });
  const bytes = new Uint8Array([0, 128, 255]);
  await expect(client.invoke('example.store', [undefined, bytes, null], 1)).resolves.toBe('example.store');
  expect(invoke).toHaveBeenCalledWith(expect.objectContaining({ binaryIndex: 1, args: [undefined, bytes, null] }));
  await expect(client.httpFetch('https://example.invalid')).resolves.toBe('desktop:http.fetch');
  expect(invoke).toHaveBeenLastCalledWith(expect.objectContaining({ args: ['https://example.invalid'] }));
});

it('mocks decoded images as high-level calls and constructs raw images locally', async () => {
  const source = Uint8Array.of(99, 1, 2, 3, 4, 99);
  const view = new DataView(source.buffer, 1, 4);
  const decoded = { width: 1, height: 1, rgba: Uint8Array.of(1, 2, 3, 4).buffer };
  const invoke = vi.fn(() => decoded);
  const client = setup({ invoke });

  await expect(client.imageFromBytes(view)).resolves.toEqual(decoded);
  expect(invoke).toHaveBeenLastCalledWith(expect.objectContaining({ name: 'desktop:image.fromBytes', args: [view] }));
  await expect(client.imageFromFile('assets', 'icon.png')).resolves.toEqual(decoded);
  expect(invoke).toHaveBeenLastCalledWith(expect.objectContaining({
    name: 'desktop:image.fromFile', args: ['assets', 'icon.png'],
  }));
  invoke.mockClear();

  const raw = client.imageFromRgba(1, 1, view);
  source.fill(0);
  expect(raw).toEqual(decoded);
  expect(() => client.imageFromRgba(4097, 1, view)).toThrow(RangeError);
  expect(() => client.imageFromRgba(1, 1, source.buffer)).toThrow(RangeError);
  expect(invoke).not.toHaveBeenCalled();
});

it('recognizes only declared errors and maps stream failures after the first item', async () => {
  const error = bindingError('Missing', 'missing', 'Missing file', 'input');
  const client = setup({
    invoke() { throw error; },
    stream: function* () { yield 1; throw error; },
  });
  expect(client.isBindingError(error)).toBe(true);
  expect(client.isBindingError({ ...error })).toBe(false);
  await expect(client.invoke('read', [])).rejects.toMatchObject({ name: 'Missing', code: 'missing', details: 'input' });
  const stream = client.stream('read', [], e => {
    expect(e).toBe(error);
    throw new Error('remapped');
  });
  await expect(stream.next()).resolves.toEqual({ done: false, value: 1 });
  await expect(stream.next()).rejects.toThrow('remapped');
});

it('handles once, listener replacement during delivery and stale unsubscribe functions', () => {
  const client = setup();
  const replaced = vi.fn();
  client.once('pulse', () => {
    off();
    client.on('pulse', replaced);
  });
  const off = client.on('pulse', replaced);
  host!.emit('pulse', 1);
  expect(replaced).not.toHaveBeenCalled();
  off();
  host!.emit('pulse', 2);
  expect(replaced.mock.calls).toEqual([[2]]);
});

it('rejects duplicate requests and clears prior document state', async () => {
  const client = setup();
  const off = client.handle('selection', async text => 'selected ' + text);
  expect(() => client.handle('selection', vi.fn())).toThrow('duplicate_handler');
  await expect(host!.request('selection', 'text')).resolves.toBe('selected text');
  off();
  await expect(host!.request('selection')).rejects.toThrow('no_handler');
  await expect(client.invoke('unexpected', [])).rejects.toThrow('unexpected');
  const old = host!;
  old.dispose();
  const next = setup();
  old.dispose();
  expect(() => old.emit('pulse', 1)).toThrow('document_replaced');
  expect(() => next.handle('selection', vi.fn())).not.toThrow();
});

it('cancels pending work on caller abort and disposal', async () => {
  const invoke = vi.fn(() => new Promise<never>(() => {}));
  const client = setup({ invoke });
  const caller = new AbortController();
  const pending = client.invoke('query', [], undefined, caller.signal);
  caller.abort();
  await expect(pending).rejects.toMatchObject({ name: 'AbortError' });
  await expect(client.invoke('query', [], undefined, caller.signal)).rejects.toMatchObject({ name: 'AbortError' });
  expect(invoke).toHaveBeenCalledOnce();
  const other = client.invoke('query', []);
  host!.dispose();
  await expect(other).rejects.toThrow('document_replaced');
  expect('__sharpite' in globalThis).toBe(false);
});

it('cancels a stalled stream read and releases a stopped reader', async () => {
  const closed = vi.fn();
  const client = setup({
    async *stream({ signal }) {
      signal.addEventListener('abort', closed, { once: true });
      yield 1;
      await new Promise(() => {});
    },
  });
  const first = client.stream('items', []);
  await first.next();
  await first.return!();
  expect(closed).toHaveBeenCalledOnce();
  const second = client.stream('items', []);
  await second.next();
  const pending = second.next();
  host!.dispose();
  await expect(pending).rejects.toThrow('document_replaced');
  expect(closed).toHaveBeenCalledTimes(2);
});

it('never overwrites a bridge or removes a replacement', () => {
  setup();
  expect(() => mockSharpite()).toThrow('already installed');
  const replacement = {};
  Object.defineProperty(globalThis, '__sharpite', { configurable: true, value: replacement });
  try {
    host!.dispose();
    expect(Reflect.get(globalThis, '__sharpite')).toBe(replacement);
    expect(() => mockSharpite()).toThrow('already installed');
  } finally { Reflect.deleteProperty(globalThis, '__sharpite'); }
});
