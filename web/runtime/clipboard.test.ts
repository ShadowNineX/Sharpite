import { describe, expect, it, vi } from 'vitest';
import { readClipboardImage, writeClipboardImage } from './clipboard.js';

async function* parts(...chunks: ArrayBuffer[]) {
  yield* chunks;
}

function header(width: number, height: number) {
  const buffer = new ArrayBuffer(8);
  const view = new DataView(buffer);
  view.setInt32(0, width, true);
  view.setInt32(4, height, true);
  return buffer;
}

describe('clipboard images', () => {
  it('distinguishes no image from an image and rejects incomplete streams', async () => {
    await expect(readClipboardImage(parts())).resolves.toBeNull();
    const bytes = Uint8Array.of(1, 2, 3, 128).buffer;
    await expect(readClipboardImage(parts(header(1, 1), bytes))).resolves.toEqual({ width: 1, height: 1, rgba: bytes });
    await expect(readClipboardImage(parts(header(2, 1), bytes))).rejects.toThrow('invalid_clipboard_image');
  });

  it('sends bounded chunks using the caller view and a stable snapshot', async () => {
    const size = 1024 * 513 * 4;
    const underlying = new Uint8Array(size + 6);
    const pixels = underlying.subarray(3, size + 3);
    pixels[0] = 35;
    pixels[size - 1] = 95;
    const invoke = vi.fn(async (_name: string, args: unknown[], _index?: number) => {
      if (args.length === 2) {
        pixels.fill(0);
        return 'ticket';
      }
    });
    await writeClipboardImage(1024, 513, new DataView(pixels.buffer, pixels.byteOffset, pixels.byteLength), invoke);
    const chunks = invoke.mock.calls.slice(1).map(call => call[1][2] as Uint8Array);
    expect(chunks.map(chunk => chunk.byteLength)).toEqual([524288, 524288, 524288, 524288, 4096]);
    expect(chunks[0][0]).toBe(35);
    expect(chunks.at(-1)?.at(-1)).toBe(95);
  });

  it('aborts an unfinished upload when a chunk fails', async () => {
    const invoke = vi.fn(async (name: string) => {
      if (name.endsWith('beginImageWrite')) return 'ticket';
      if (name.endsWith('writeImageChunk')) throw new Error('transfer failed');
    });
    await expect(writeClipboardImage(1, 1, new Uint8Array(4), invoke)).rejects.toThrow('transfer failed');
    expect(invoke).toHaveBeenLastCalledWith('desktop:clipboard.abortImageWrite', ['ticket']);
  });
});
