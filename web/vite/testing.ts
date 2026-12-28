/** A generated binding or desktop operation observed in a frontend test. */
export interface MockCall {
  readonly name: string;
  readonly args: readonly unknown[];
  readonly binaryIndex?: number;
  readonly signal: AbortSignal;
}

export interface MockOptions {
  /** Handle a single result. Use the generated client's wire names, such as desktop:windows.list. */
  invoke?: (call: MockCall) => unknown;
  /** Called on the first read of a generated stream. */
  stream?: (call: MockCall) => AsyncIterable<unknown> | Iterable<unknown>;
}

/** Controls one test document. Dispose before installing another mock in the same realm. */
export interface MockHost {
  emit(name: string, value: unknown): void;
  request(name: string, value?: unknown): Promise<unknown>;
  dispose(): void;
}

const declared = new WeakSet<Error>();

/** Throw this from a mock to exercise the generated client's declared error mapping. */
export function bindingError(name: string, code: string, message: string, details?: unknown): Error {
  const error = Object.assign(new Error(message), { name, code, details });
  declared.add(error);
  return error;
}

type Listener = (payload: unknown) => unknown;

// Keep validation local so the packaged testing entry has no runtime-bridge dependency.
function imageFromRgba(width: number, height: number, rgba: ArrayBuffer | ArrayBufferView) {
  if (!Number.isInteger(width) || !Number.isInteger(height) ||
      width < 1 || height < 1 || width > 4096 || height > 4096)
    throw new RangeError('Image sides must be between 1 and 4096 pixels');
  const bytes = rgba instanceof ArrayBuffer ? new Uint8Array(rgba)
    : ArrayBuffer.isView(rgba) ? new Uint8Array(rgba.buffer, rgba.byteOffset, rgba.byteLength)
    : undefined;
  if (!bytes) throw new TypeError('Expected an ArrayBuffer or view');
  if (bytes.byteLength !== width * height * 4) throw new RangeError('Expected four bytes per image pixel');
  return { width, height, rgba: new Uint8Array(bytes).buffer };
}

async function cancellable<T>(signal: AbortSignal, work: () => T) {
  signal.throwIfAborted();
  let abort!: () => void;
  const cancelled = new Promise<never>((_, reject) => {
    abort = () => reject(signal.reason);
    signal.addEventListener('abort', abort, { once: true });
  });
  try { return await Promise.race([work(), cancelled]); }
  finally { signal.removeEventListener('abort', abort); }
}

/** Install a test-only host for generated clients in Node or a browser without a native bridge. */
export function mockSharpite(options: MockOptions = {}): MockHost {
  if ('__sharpite' in globalThis) throw new Error('A Sharpite bridge is already installed.');
  const lifetime = new AbortController();
  const { signal } = lifetime;
  const events = new Map<string, Map<Listener, symbol>>();
  const requests = new Map<string, Listener>();

  function invoke(name: string, args: unknown[], binaryIndex?: number, caller?: AbortSignal) {
    const active = caller ? AbortSignal.any([signal, caller]) : signal;
    return cancellable(active, () => {
      if (!options.invoke) throw new Error('Unhandled Sharpite call: ' + name);
      return options.invoke({ name, args, binaryIndex, signal: active });
    });
  }

  async function* stream(name: string, args: unknown[], rethrow?: (error: unknown) => never, binaryIndex?: number) {
    const reader = new AbortController();
    const active = AbortSignal.any([signal, reader.signal]);
    try {
      active.throwIfAborted();
      if (!options.stream) throw new Error('Unhandled Sharpite stream: ' + name);
      const source = options.stream({ name, args, binaryIndex, signal: active });
      const items = (async function* () { yield* source; })();
      try {
        while (true) {
          const item = await cancellable(active, () => items.next());
          if (item.done) return;
          yield item.value;
        }
      } finally {
        reader.abort();
        const close = items.return(undefined);
        // A non-cooperative source may still have a pending next() after disposal.
        if (signal.aborted) void close.catch(() => {});
        else await close;
      }
    } catch (error) {
      if (rethrow) rethrow(error);
      throw error;
    } finally { reader.abort(); }
  }

  function on(name: string, fn: Listener) {
    signal.throwIfAborted();
    const listeners = events.get(name) ?? new Map<Listener, symbol>();
    events.set(name, listeners);
    const registration = listeners.get(fn) ?? Symbol();
    listeners.set(fn, registration);
    return () => {
      if (listeners.get(fn) !== registration) return;
      listeners.delete(fn);
      if (!listeners.size) events.delete(name);
    };
  }

  // Special adapters expose high-level arguments and results in tests. No real I/O is performed.
  const operation = (name: string) => (...args: unknown[]) => invoke('desktop:' + name, args);
  const bridge = Object.freeze({
    invoke, stream, on,
    isBindingError: (error: Error) => declared.has(error),
    httpFetch: operation('http.fetch'),
    httpUploadFile: operation('http.uploadFile'),
    httpDownloadFile: operation('http.downloadFile'),
    webSocketConnect: operation('webSocket.connect'),
    fileOpen: operation('fs.open'),
    shellExecute: operation('shell.execute'),
    shellSpawn: operation('shell.spawn'),
    clipboardReadImage: operation('clipboard.readImage'),
    clipboardWriteImage: operation('clipboard.writeImage'),
    imageFromBytes: operation('image.fromBytes'),
    imageFromFile: operation('image.fromFile'),
    imageFromRgba,
    once(name: string, fn: Listener) {
      const off = on(name, value => { off(); return fn(value); });
      return off;
    },
    handle(name: string, fn: Listener) {
      signal.throwIfAborted();
      if (requests.has(name)) throw new Error('duplicate_handler');
      requests.set(name, fn);
      return () => { if (requests.get(name) === fn) requests.delete(name); };
    },
  });
  Object.defineProperty(globalThis, '__sharpite', { configurable: true, value: bridge });
  return {
    emit(name, value) {
      signal.throwIfAborted();
      const listeners = events.get(name);
      if (!listeners) return;
      for (const [fn, registration] of [...listeners]) {
        if (listeners.get(fn) === registration) fn(value);
      }
    },
    request(name, value) {
      return cancellable(signal, () => {
        const handler = requests.get(name);
        if (!handler) throw new Error('no_handler');
        return handler(value);
      });
    },
    dispose() {
      if (signal.aborted) return;
      lifetime.abort(new Error('document_replaced'));
      for (const listeners of events.values()) listeners.clear();
      events.clear();
      requests.clear();
      if (Object.getOwnPropertyDescriptor(globalThis, '__sharpite')?.value === bridge)
        Reflect.deleteProperty(globalThis, '__sharpite');
    },
  };
}
