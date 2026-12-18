/** One file of a picked folder and where it sits in it. */
export interface FolderFile {
  path: string;
  blob: Blob;
}

/** Why a folder was not zipped, in words for the person who picked it. */
export class FolderZipError extends Error {}

/**
 * Folders never worth sending: installed packages, caches and history. The server leaves them out too;
 * this is so picking a folder with a 500 MB node_modules does not read it first.
 */
const SkippedFolders: ReadonlySet<string> = new Set([
  'node_modules', '.git', '.next', '.nuxt', '.svelte-kit', '.angular', '.turbo', '.parcel-cache',
  '__pycache__', '.venv', 'venv', '.pytest_cache', '.gradle', '.vs', '.idea'
]);

/** A plain zip's file count is a 16-bit number. */
const MaxZipEntries = 65_535;

/** Files of an `<input webkitdirectory>` that are the project's own. */
export function projectFiles(files: Iterable<File>): FolderFile[] {
  return Array.from(files)
    .map(file => ({ path: file.webkitRelativePath || file.name, blob: file as Blob }))
    .filter(file => !file.path.split('/').slice(0, -1).some(folder => SkippedFolders.has(folder)));
}

/** Zips the files in the browser, so the server takes one kind of upload. Stops as soon as `maxBytes` is passed. */
export async function zipFolder(files: readonly FolderFile[], maxBytes: number): Promise<Blob> {
  if (files.length === 0) {
    throw new FolderZipError('That folder has no project files in it. Choose the folder that holds your app\'s code.');
  }
  if (files.length > MaxZipEntries) {
    throw new FolderZipError('That folder has too many files. Choose only the folder that holds your app\'s code.');
  }

  const parts: BlobPart[] = [];
  const directory: BlobPart[] = [];
  let offset = 0;
  let directorySize = 0;
  for (const file of files) {
    const name = new TextEncoder().encode(file.path);
    const raw = new Uint8Array(await readFile(file));
    const stream = new Blob([raw]).stream().pipeThrough(new CompressionStream('deflate-raw'));
    const packed = new Uint8Array(await new Response(stream).arrayBuffer());
    const checksum = crc32(raw);

    const local = record(30, 0x04034b50, view => writeCommon(view, 4, checksum, packed.length, raw.length, name.length));
    parts.push(local, name, packed);

    const entry = record(46, 0x02014b50, view => {
      view.setUint16(4, 20, true);
      writeCommon(view, 6, checksum, packed.length, raw.length, name.length);
      view.setUint32(42, offset, true);
    });
    directory.push(entry, name);

    offset += local.length + name.length + packed.length;
    directorySize += entry.length + name.length;
    if (offset > maxBytes) {
      throw new FolderZipError(
        `That folder is larger than ${Math.round(maxBytes / 1024 / 1024)} MB zipped. Remove large files your app doesn't need and try again.`);
    }
  }

  const end = record(22, 0x06054b50, view => {
    view.setUint16(8, files.length, true);
    view.setUint16(10, files.length, true);
    view.setUint32(12, directorySize, true);
    view.setUint32(16, offset, true);
  });
  return new Blob([...parts, ...directory, end], { type: 'application/zip' });
}

async function readFile(file: FolderFile): Promise<ArrayBuffer> {
  try {
    return await file.blob.arrayBuffer();
  } catch {
    // Browsers read lazily: a file deleted or locked since the folder was picked fails here.
    throw new FolderZipError(`We couldn't read "${file.path}". Close any program using it and choose the folder again.`);
  }
}

function record(size: number, signature: number, write: (view: DataView) => void) {
  const bytes = new Uint8Array(size);
  const view = new DataView(bytes.buffer);
  view.setUint32(0, signature, true);
  write(view);
  return bytes;
}

/** The fields a file's local header and its directory entry share, in the same order. */
function writeCommon(view: DataView, at: number, checksum: number, packedSize: number, size: number, nameLength: number): void {
  view.setUint16(at, 20, true);
  view.setUint16(at + 2, 0x0800, true); // the name is UTF-8
  view.setUint16(at + 4, 8, true); // deflate
  view.setUint16(at + 8, 0x21, true); // 1 January 1980, the earliest date a zip can hold
  view.setUint32(at + 10, checksum, true);
  view.setUint32(at + 14, packedSize, true);
  view.setUint32(at + 18, size, true);
  view.setUint16(at + 22, nameLength, true);
}

const CrcTable = Uint32Array.from({ length: 256 }, (_, n) => {
  let value = n;
  for (let bit = 0; bit < 8; bit++) {
    value = value & 1 ? 0xedb88320 ^ (value >>> 1) : value >>> 1;
  }
  return value;
});

function crc32(bytes: Uint8Array): number {
  let crc = 0xffffffff;
  for (const byte of bytes) {
    crc = CrcTable[(crc ^ byte) & 0xff] ^ (crc >>> 8);
  }
  return (crc ^ 0xffffffff) >>> 0;
}
