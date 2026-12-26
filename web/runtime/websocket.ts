export interface WebSocketOptions {
  headers?: HeadersInit;
  protocols?: readonly string[];
  signal?: AbortSignal;
  maxMessageSize?: number;
  readBufferSize?: number;
  sendFragmentSize?: number;
  maxWriteBufferSize?: number;
  keepAliveIntervalMs?: number;
  keepAliveTimeoutMs?: number;
}

export type HostWebSocketMessage = { type: 'text'; data: string } | { type: 'binary'; data: ArrayBuffer } |
  { type: 'close'; code: number | null; reason: string };

export interface HostWebSocket {
  readonly protocol: string;
  readonly messages: AsyncIterableIterator<HostWebSocketMessage, void>;
  send(data: string | ArrayBuffer | ArrayBufferView): Promise<void>;
  close(code?: number, reason?: string): Promise<void>;
  abort(): void;
}

const done = { done: true, value: undefined } as const;
const hardLimit = 512 * 1024;

function bounded(value: number | undefined, min: number, max: number) {
  if (value !== undefined && (!Number.isSafeInteger(value) || value < min || value > max))
    throw new RangeError(`Expected a WebSocket option between ${min} and ${max}.`);
  return value;
}

export async function connectThroughHost(url: string | URL, options: WebSocketOptions | undefined,
  open: (args: unknown[]) => AsyncIterableIterator<unknown, void>,
  invoke: (name: string, args: unknown[], binaryIndex?: number) => Promise<unknown>): Promise<HostWebSocket> {
  const { signal, protocols = [] } = options ?? {};
  signal?.throwIfAborted();
  const headers: [string, string][] = [];
  new Headers(options?.headers).forEach((value, name) => headers.push([name, value]));
  const maxMessageSize = bounded(options?.maxMessageSize, 1, hardLimit);
  const messageLimit = maxMessageSize ?? hardLimit;
  const queueLimit = bounded(options?.maxWriteBufferSize, 1, 32 * hardLimit) ?? 32 * hardLimit;
  const request = {
    url: String(url), headers, protocols: [...protocols], maxMessageSize,
    readBufferSize: bounded(options?.readBufferSize, 256, 131072),
    sendFragmentSize: bounded(options?.sendFragmentSize, 256, hardLimit),
    keepAliveIntervalMs: bounded(options?.keepAliveIntervalMs, 1000, 300000),
    keepAliveTimeoutMs: bounded(options?.keepAliveTimeoutMs, 1000, 300000),
  };
  signal?.throwIfAborted();
  const stream = open([request]);
  let finished = false;
  let closeTimer: ReturnType<typeof setTimeout> | undefined;

  function finish() {
    if (finished) return;
    finished = true;
    clearTimeout(closeTimer);
    signal?.removeEventListener('abort', finish);
    void stream.return?.().catch(() => undefined);
  }

  signal?.addEventListener('abort', finish, { once: true });
  try {
    const first = await stream.next();
    signal?.throwIfAborted();
    const head = first.value as { id?: unknown; protocol?: unknown } | null | undefined;
    if (first.done || typeof head?.id !== 'string' || typeof head.protocol !== 'string') throw new Error('invalid_websocket_response');
    const { id, protocol } = head;
    let writing = Promise.resolve();
    let pendingWrites = 0;
    let pendingBytes = 0;
    let reading = false;
    let closing: Promise<void> | undefined;

    function write(name: string, args: unknown[], binaryIndex?: number) {
      const request = writing.then(async () => {
        if (finished) throw new Error('websocket_closed');
        await invoke(`desktop:webSocket.${name}`, [id, ...args], binaryIndex);
      });
      writing = request.catch(() => undefined);
      return request;
    }

    const messages: HostWebSocket['messages'] = {
      async next() {
        if (finished) return done;
        if (reading) throw new Error('stream_busy');
        reading = true;
        try {
          const item = await stream.next();
          if (item.done || finished) {
            finish();
            return done;
          }
          const value = item.value;
          if (typeof value === 'string') return { done: false, value: { type: 'text', data: value } };
          if (value instanceof ArrayBuffer) return { done: false, value: { type: 'binary', data: value } };
          if (isClose(value)) {
            finish();
            return { done: false, value: { type: 'close', code: value.code, reason: value.reason } };
          }
          throw new Error('invalid_websocket_message');
        } catch (error) {
          finish();
          throw error;
        } finally { reading = false; }
      },
      async return() { finish(); return done; },
      [Symbol.asyncIterator]() { return this; },
    };

    return Object.freeze({ protocol, messages,
      async send(data: string | ArrayBuffer | ArrayBufferView) {
        if (finished || closing) throw new Error('websocket_closed');
        if (pendingWrites >= 32) throw new Error('too_many_calls');
        if ((typeof data === 'string' ? data.length : data.byteLength) > messageLimit) throw new Error('binary_limit');
        const size = typeof data === 'string' ? new TextEncoder().encode(data).byteLength : data.byteLength;
        if (size > messageLimit) throw new Error('binary_limit');
        if (pendingBytes + size > queueLimit) throw new Error('write_buffer_full');
        pendingBytes += size;
        ++pendingWrites;
        try {
          if (typeof data === 'string') await write('sendText', [data]);
          else {
            // Snapshot the view before an earlier send can delay this write.
            const bytes = ArrayBuffer.isView(data) ? new Uint8Array(data.buffer, data.byteOffset, data.byteLength) : new Uint8Array(data);
            await write('sendBinary', [bytes.slice()], 1);
          }
        } finally { --pendingWrites; pendingBytes -= size; }
      },
      close(code = 1000, reason = '') {
        if (finished) return Promise.resolve();
        if (!Number.isInteger(code) || (code !== 1000 && (code < 3000 || code > 4999)) ||
          new TextEncoder().encode(reason).byteLength > 123) return Promise.reject(new TypeError('Invalid WebSocket close code or reason.'));
        closing ??= write('close', [code, reason]).then(() => {
          if (!finished) closeTimer = setTimeout(finish, 5500);
        }, error => { finish(); throw error; });
        return closing;
      },
      abort: finish,
    });
  } catch (error) {
    finish();
    throw error;
  }
}

function isClose(value: unknown): value is { code: number | null; reason: string } {
  if (typeof value !== 'object' || value === null || !('code' in value) || !('reason' in value)) return false;
  return (value.code === null || typeof value.code === 'number') && typeof value.reason === 'string';
}
