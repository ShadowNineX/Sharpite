type Invoke = (name: string, args: unknown[], binaryIndex?: number) => Promise<unknown>;
type SeekOrigin = 'start' | 'current' | 'end';

const chunkLimit = 512 * 1024;
const queueLimit = 32;

export async function openFileHandle(stream: AsyncIterableIterator<unknown, void>, invoke: Invoke) {
  try {
    const opened = await stream.next();
    if (opened.done || typeof opened.value !== 'string') throw new Error('invalid_file_handle');
    const id = opened.value;
    let tail: Promise<unknown> = Promise.resolve();
    let pending = 0;
    let closing: Promise<void> | undefined;

    async function enqueue(name: string, args: unknown[] = [], binaryIndex?: number) {
      if (closing) throw new Error('fs_closed');
      if (pending >= queueLimit) throw new Error('too_many_calls');
      ++pending;
      const request = tail.then(() => invoke(`desktop:fs.${name}`, [id, ...args], binaryIndex));
      tail = request.catch(() => undefined);
      try { return await request; }
      finally { --pending; }
    }

    return Object.freeze({
      async read(length: number) {
        if (!Number.isSafeInteger(length) || length < 1 || length > chunkLimit) throw new Error('binary_limit');
        return await enqueue('handleRead', [length]);
      },
      async write(data: ArrayBuffer | ArrayBufferView) {
        if (closing) throw new Error('fs_closed');
        if (pending >= queueLimit) throw new Error('too_many_calls');
        if (data.byteLength > chunkLimit) throw new Error('binary_limit');
        // Snapshot the selected view while earlier operations finish.
        const bytes = ArrayBuffer.isView(data) ? new Uint8Array(data.buffer, data.byteOffset, data.byteLength) : new Uint8Array(data);
        await enqueue('handleWrite', [bytes.slice()], 1);
      },
      async seek(offset: number, origin: SeekOrigin = 'start') {
        if (!Number.isSafeInteger(offset)) throw new Error('fs_limit');
        return await enqueue('handleSeek', [offset, origin]);
      },
      stat() { return enqueue('handleStat'); },
      async truncate(length = 0) {
        if (!Number.isSafeInteger(length) || length < 0) throw new Error('fs_limit');
        await enqueue('handleTruncate', [length]);
      },
      close() {
        closing ??= tail.then(async () => {
          try {
            if (!(await stream.next()).done) throw new Error('invalid_file_handle');
          } finally { await stream.return?.(); }
        });
        return closing;
      },
    });
  } catch (error) {
    await stream.return?.();
    throw error;
  }
}
