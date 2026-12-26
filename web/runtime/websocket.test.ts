import { describe, expect, it, vi } from 'vitest';
import { connectThroughHost } from './websocket.ts';

const address = 'wss://example.invalid/chat';
async function* opened() {
  yield { id: 'socket', protocol: '' };
}

describe('host WebSocket limits', () => {
  it('rejects invalid limits before connecting', async () => {
    const open = vi.fn(opened);
    for (const options of [{ maxMessageSize: 0 }, { readBufferSize: 255 }, { sendFragmentSize: 524289 },
      { maxWriteBufferSize: NaN }, { keepAliveIntervalMs: 200 }, { keepAliveTimeoutMs: 2000.1 }]) {
      await expect(connectThroughHost(address, options, open, vi.fn())).rejects.toThrow(RangeError);
    }
    expect(open).not.toHaveBeenCalled();
  });

  it('counts UTF-8 bytes and releases queue space on completion or rejection', async () => {
    const open = vi.fn(opened);
    const write = vi.fn().mockRejectedValueOnce(new Error('send failed')).mockResolvedValue(null);
    const options = { maxMessageSize: 4, readBufferSize: 512, sendFragmentSize: 1024,
      keepAliveIntervalMs: 2000, keepAliveTimeoutMs: 3000 };
    const socket = await connectThroughHost(address, { ...options, maxWriteBufferSize: 5 }, open, write);
    expect(open).toHaveBeenCalledWith([{ url: address, protocols: [], headers: [], ...options }]);
    await expect(socket.send('ÅÅÅ')).rejects.toThrow('binary_limit');
    const failure = expect(socket.send('ÅÅ')).rejects.toThrow('send failed');
    await expect(socket.send(new Uint8Array(2))).rejects.toThrow('write_buffer_full');
    await failure;
    await socket.send(new Uint8Array(4));
    await socket.send('😁');
    expect(write).toHaveBeenCalledTimes(3);
    socket.abort();
  });
});
