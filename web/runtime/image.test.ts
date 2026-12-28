import { describe, expect, it } from 'vitest';
import { imageFromRgba, readDecodedImage } from './image.js';

function header(width: number, height: number) {
  const view = new DataView(new ArrayBuffer(8));
  view.setInt32(0, width, true);
  view.setInt32(4, height, true);
  return view.buffer;
}

async function* stream(...chunks: unknown[]) {
  yield* chunks;
}

describe('desktop image', () => {
  it('copies just the supplied RGBA view', () => {
    const source = Uint8Array.of(99, 1, 2, 3, 4, 99);
    const image = imageFromRgba(1, 1, new DataView(source.buffer, 1, 4));
    source.fill(0);
    expect(new Uint8Array(image.rgba)).toEqual(Uint8Array.of(1, 2, 3, 4));
    expect(() => imageFromRgba(4097, 1, source.buffer)).toThrow(RangeError);
    expect(() => imageFromRgba(1, 1, source.buffer)).toThrow(RangeError);
  });

  it('assembles native pixels across chunk boundaries', async () => {
    const image = await readDecodedImage(stream(header(2, 1), Uint8Array.of(1, 2, 3).buffer,
      Uint8Array.of(4, 5, 6, 7, 8).buffer));
    expect(image).toEqual({ width: 2, height: 1, rgba: Uint8Array.of(1, 2, 3, 4, 5, 6, 7, 8).buffer });
  });

  it('rejects missing headers, short streams, overflow, oversized chunks and invalid dimensions', async () => {
    await expect(readDecodedImage(stream())).rejects.toThrow();
    await expect(readDecodedImage(stream(new ArrayBuffer(4)))).rejects.toThrow();
    await expect(readDecodedImage(stream(header(1, 1), new ArrayBuffer(3)))).rejects.toThrow();
    await expect(readDecodedImage(stream(header(1, 1), new ArrayBuffer(5)))).rejects.toThrow();
    await expect(readDecodedImage(stream(header(1, 1), new ArrayBuffer(0)))).rejects.toThrow();
    await expect(readDecodedImage(stream(header(1024, 129), new ArrayBuffer(512 * 1024 + 1)))).rejects.toThrow();
    await expect(readDecodedImage(stream(header(1, 4097)))).rejects.toThrow();
    await expect(readDecodedImage(stream(header(-1, 1)))).rejects.toThrow();
  });

  it('closes the iterator on protocol violations and retains host failures', async () => {
    let closed = false;
    async function* invalid() {
      try { yield 'invalid'; }
      finally { closed = true; }
    }
    await expect(readDecodedImage(invalid())).rejects.toThrow('invalid_decoded_image');
    expect(closed).toBe(true);

    const failure = new Error('host rejected image');
    async function* denied() {
      yield header(1, 1);
      throw failure;
    }
    await expect(readDecodedImage(denied())).rejects.toBe(failure);
  });
});
