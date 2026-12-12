/**
 * Reads a video's length from its MP4/MOV container (moov → mvhd box) by reading a few small
 * pieces of the file, never the whole video. Mirrors backend VideoMatching/Mp4Duration.cs.
 */

/** Random-access reader: returns up to `length` bytes starting at `offset`. */
export interface ByteReader {
  size: number;
  read(offset: number, length: number): Promise<Uint8Array>;
}

const u32 = (b: Uint8Array, i: number) => ((b[i] << 24) >>> 0) + (b[i + 1] << 16) + (b[i + 2] << 8) + b[i + 3];
const u64 = (b: Uint8Array, i: number) => u32(b, i) * 2 ** 32 + u32(b, i + 4); // exact up to 2^53, plenty here
const ascii = (b: Uint8Array, i: number) => String.fromCharCode(b[i], b[i + 1], b[i + 2], b[i + 3]);

export async function readMp4DurationSeconds(reader: ByteReader): Promise<number | null> {
  try {
    return await findMvhd(reader, 0, reader.size, 0);
  } catch {
    return null;
  }
}

async function findMvhd(r: ByteReader, start: number, end: number, depth: number): Promise<number | null> {
  if (depth > 4) return null;
  let pos = start;
  for (let boxes = 0; pos + 8 <= end && boxes < 10_000; boxes++) {
    const h = await r.read(pos, 16);
    if (h.length < 8) return null;
    let size = u32(h, 0);
    const type = ascii(h, 4);
    let headerLength = 8;
    if (size === 1) {
      if (h.length < 16) return null;
      size = u64(h, 8);
      headerLength = 16;
    } else if (size === 0) {
      size = end - pos;
    }
    if (size < headerLength || pos + size > end) return null;

    if (type === 'moov') return findMvhd(r, pos + headerLength, pos + size, depth + 1);
    if (type === 'mvhd') return readMvhd(r, pos + headerLength);
    pos += size;
  }
  return null;
}

async function readMvhd(r: ByteReader, bodyStart: number): Promise<number | null> {
  const b = await r.read(bodyStart, 32);
  if (b.length < 20) return null;
  const version = b[0];
  // after version(1)+flags(3): v1 = creation(8) modification(8) timescale(4) duration(8); v0 = 4/4/4/4
  const timescale = version === 1 ? u32(b, 20) : u32(b, 12);
  const duration = version === 1 ? u64(b, 24) : u32(b, 16);
  return timescale === 0 ? null : duration / timescale;
}
