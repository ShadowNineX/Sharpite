type Invoke = (name: string, args: unknown[], binaryIndex?: number) => Promise<unknown>;

const chunkLimit = 512 * 1024;
const headerSize = 8;
const maxPixels = Math.floor((64 * 1024 * 1024 - headerSize) / 4);

function byteCount(width: number, height: number) {
  if (!Number.isSafeInteger(width) || !Number.isSafeInteger(height) ||
      width < 1 || height < 1 || width * height > maxPixels) throw new RangeError('Invalid clipboard image dimensions');
  return width * height * 4;
}

export async function readClipboardImage(chunks: AsyncIterable<unknown>) {
  let image: { width: number; height: number; rgba: ArrayBuffer } | undefined;
  let offset = 0;
  for await (const chunk of chunks) {
    if (!(chunk instanceof ArrayBuffer)) throw new Error('invalid_clipboard_image');
    if (!image) {
      if (chunk.byteLength !== headerSize) throw new Error('invalid_clipboard_image');
      const header = new DataView(chunk);
      const width = header.getInt32(0, true);
      const height = header.getInt32(4, true);
      image = { width, height, rgba: new ArrayBuffer(byteCount(width, height)) };
      continue;
    }
    if (!chunk.byteLength || chunk.byteLength > chunkLimit || chunk.byteLength > image.rgba.byteLength - offset)
      throw new Error('invalid_clipboard_image');
    new Uint8Array(image.rgba).set(new Uint8Array(chunk), offset);
    offset += chunk.byteLength;
  }
  if (image && offset !== image.rgba.byteLength) throw new Error('invalid_clipboard_image');
  return image ?? null;
}

export async function writeClipboardImage(width: number, height: number, rgba: ArrayBuffer | ArrayBufferView, invoke: Invoke) {
  const expected = byteCount(width, height);
  const view = rgba instanceof ArrayBuffer ? new Uint8Array(rgba)
    : ArrayBuffer.isView(rgba) ? new Uint8Array(rgba.buffer, rgba.byteOffset, rgba.byteLength)
    : undefined;
  if (!view || view.byteLength !== expected) throw new RangeError('Expected four bytes per clipboard image pixel');
  const pixels = new Uint8Array(view);
  const id = await invoke('desktop:clipboard.beginImageWrite', [width, height]);
  if (typeof id !== 'string') throw new Error('invalid_clipboard_upload');
  try {
    for (let offset = 0; offset < expected; offset += chunkLimit)
      await invoke('desktop:clipboard.writeImageChunk', [id, offset, pixels.subarray(offset, offset + chunkLimit)], 2);
  } catch (error) {
    void invoke('desktop:clipboard.abortImageWrite', [id]).catch(() => undefined);
    throw error;
  }
}
