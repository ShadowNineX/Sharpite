const maxSide = 4096;
const headerSize = 8;
const chunkLimit = 512 * 1024;

function byteCount(width: number, height: number) {
  if (!Number.isInteger(width) || !Number.isInteger(height) ||
      width < 1 || height < 1 || width > maxSide || height > maxSide)
    throw new RangeError('Image sides must be between 1 and 4096 pixels');
  return width * height * 4;
}

export function imageBytes(data: ArrayBuffer | ArrayBufferView) {
  if (data instanceof ArrayBuffer) return new Uint8Array(data);
  if (ArrayBuffer.isView(data)) return new Uint8Array(data.buffer, data.byteOffset, data.byteLength);
  throw new TypeError('Expected an ArrayBuffer or view');
}

export function imageFromRgba(width: number, height: number, rgba: ArrayBuffer | ArrayBufferView) {
  const expected = byteCount(width, height);
  const bytes = imageBytes(rgba);
  if (bytes.byteLength !== expected) throw new RangeError('Expected four bytes per image pixel');
  return { width, height, rgba: new Uint8Array(bytes).buffer };
}

export async function readDecodedImage(chunks: AsyncIterable<unknown>) {
  let image: { width: number; height: number; rgba: ArrayBuffer } | undefined;
  let offset = 0;
  for await (const chunk of chunks) {
    if (!(chunk instanceof ArrayBuffer)) throw new Error('invalid_decoded_image');
    if (!image) {
      if (chunk.byteLength !== headerSize) throw new Error('invalid_decoded_image');
      const header = new DataView(chunk);
      const width = header.getInt32(0, true);
      const height = header.getInt32(4, true);
      image = { width, height, rgba: new ArrayBuffer(byteCount(width, height)) };
      continue;
    }
    if (!chunk.byteLength || chunk.byteLength > chunkLimit || chunk.byteLength > image.rgba.byteLength - offset)
      throw new Error('invalid_decoded_image');
    new Uint8Array(image.rgba).set(new Uint8Array(chunk), offset);
    offset += chunk.byteLength;
  }
  if (!image || offset !== image.rgba.byteLength) throw new Error('invalid_decoded_image');
  return image;
}
