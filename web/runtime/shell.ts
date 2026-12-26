export type ShellOptions = { args?: readonly string[]; signal?: AbortSignal; profile?: string };
export type ShellEvent = { type: 'stdout' | 'stderr'; data: Uint8Array<ArrayBuffer> } |
  { type: 'exit'; code: number };
export type ShellOutput = { code: number; stdout: Uint8Array<ArrayBuffer>; stderr: Uint8Array<ArrayBuffer> };

export interface HostProcess {
  readonly pid: number;
  readonly events: AsyncIterableIterator<ShellEvent, void>;
  write(data: string | ArrayBuffer | ArrayBufferView): Promise<void>;
  closeInput(): Promise<void>;
  kill(): Promise<void>;
  abort(): void;
}

type OpenStream = (args: unknown[]) => AsyncIterableIterator<unknown, void>;
type Invoke = (name: string, args: unknown[], binaryIndex?: number) => Promise<unknown>;
const outputLimit = 4 * 1024 * 1024;
const inputLimit = 64 * 1024;
const done = { done: true, value: undefined } as const;

async function openProcess(name: string, options: ShellOptions | undefined, capture: boolean, open: OpenStream) {
  const { args = [], signal, profile } = options ?? {};
  if (profile !== undefined && (typeof profile !== 'string' || !/^[a-zA-Z0-9._-]{1,80}$/.test(profile)))
    throw new TypeError('Invalid command profile');
  signal?.throwIfAborted();
  const stream = open([name, profile === undefined ? [...args] : { args: [...args], profile }]);
  let closed = false;
  let reading = false;
  function finish() {
    if (closed) return;
    closed = true;
    signal?.removeEventListener('abort', finish);
    void stream.return?.().catch(() => undefined);
  }
  signal?.addEventListener('abort', finish, { once: true });

  try {
    const first = await stream.next();
    signal?.throwIfAborted();
    const head = first.value as { id?: unknown; pid?: unknown } | null | undefined;
    if (first.done || typeof head?.pid !== 'number' || !Number.isSafeInteger(head.pid) || head.pid <= 0 ||
      (capture ? head.id !== null : typeof head.id !== 'string' || !/^[0-9a-f]{32}$/.test(head.id)))
      throw new Error('invalid_shell_response');

    const events: HostProcess['events'] = {
      async next() {
        signal?.throwIfAborted();
        if (closed) return done;
        if (reading) throw new Error('stream_busy');
        reading = true;
        try {
          const result = await stream.next();
          signal?.throwIfAborted();
          if (closed) return done;
          if (result.done) throw new Error('missing_shell_exit');
          const value = result.value;
          if (value instanceof ArrayBuffer) {
            const frame = new Uint8Array(value);
            if (frame.length < 2 || (frame[0] !== 0 && frame[0] !== 1)) throw new Error('invalid_shell_output');
            return { done: false, value: { type: frame[0] === 0 ? 'stdout' : 'stderr', data: frame.subarray(1) } };
          }
          if (typeof value !== 'object' || value === null || !('exitCode' in value) ||
            typeof value.exitCode !== 'number' || !Number.isInteger(value.exitCode))
            throw new Error('invalid_shell_exit');
          finish();
          return { done: false, value: { type: 'exit', code: value.exitCode } };
        } catch (error) {
          finish();
          throw error;
        } finally { reading = false; }
      },
      async return() { finish(); return done; },
      [Symbol.asyncIterator]() { return this; },
    };
    return { id: head.id, pid: head.pid, events, finish, isClosed: () => closed };
  } catch (error) {
    finish();
    throw error;
  }
}

export async function executeCommand(name: string, options: ShellOptions | undefined, open: OpenStream): Promise<ShellOutput> {
  const { events } = await openProcess(name, options, true, open);
  const chunks = { stdout: [] as Uint8Array<ArrayBuffer>[], stderr: [] as Uint8Array<ArrayBuffer>[] };
  const bytes = { stdout: 0, stderr: 0 };
  for await (const event of events) {
    if (event.type === 'exit')
      return { code: event.code, stdout: flatten(chunks.stdout, bytes.stdout), stderr: flatten(chunks.stderr, bytes.stderr) };
    bytes[event.type] += event.data.byteLength;
    if (bytes.stdout + bytes.stderr > outputLimit) throw new Error('binary_limit');
    chunks[event.type].push(event.data);
  }
  throw new Error('missing_shell_exit');
}

function flatten(chunks: Uint8Array<ArrayBuffer>[], length: number) {
  const result = new Uint8Array(length);
  let offset = 0;
  for (const chunk of chunks) {
    result.set(chunk, offset);
    offset += chunk.byteLength;
  }
  return result;
}

export async function spawnCommand(name: string, options: ShellOptions | undefined, open: OpenStream,
  invoke: Invoke): Promise<HostProcess> {
  const { id, pid, events, finish, isClosed } = await openProcess(name, options, false, open);
  let tail = Promise.resolve();
  let close: Promise<void> | undefined;
  let pending = 0;
  function call(method: string, bytes?: Uint8Array<ArrayBuffer>) {
    if (isClosed()) return Promise.reject(new Error('command_closed'));
    return (bytes ? invoke(method, [id, bytes], 1) : invoke(method, [id])).then(() => undefined);
  }
  function queue(method: string, bytes?: Uint8Array<ArrayBuffer>) {
    const operation = tail.then(() => call(method, bytes));
    tail = operation.catch(() => undefined);
    return operation;
  }
  return Object.freeze({ pid, events, abort: finish,
    async write(data: string | ArrayBuffer | ArrayBufferView) {
      if (close || isClosed()) throw new Error('command_input_closed');
      if (pending >= 32) throw new Error('too_many_calls');
      if ((typeof data === 'string' ? data.length : data.byteLength) > inputLimit) throw new Error('binary_limit');
      const bytes = typeof data === 'string' ? new TextEncoder().encode(data) : ArrayBuffer.isView(data)
        ? new Uint8Array(data.buffer, data.byteOffset, data.byteLength).slice() : new Uint8Array(data.slice(0));
      if (bytes.byteLength > inputLimit) throw new Error('binary_limit');
      ++pending;
      try { await queue('desktop:shell.write', bytes); }
      finally { --pending; }
    },
    closeInput() {
      close ??= queue('desktop:shell.closeInput').catch(error => { close = undefined; throw error; });
      return close;
    },
    kill: () => call('desktop:shell.kill')
  });
}
