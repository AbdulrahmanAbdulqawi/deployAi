import { FolderZipError, projectFiles, zipFolder } from './folder-zip';
import { uploadIdOf } from './uploaded-project';

describe('zipFolder', () => {
  const file = (path: string, content: string) => ({ path, blob: new Blob([content]) });

  /** Reads the zip back through its directory, as the server does. */
  async function unzip(zip: Blob): Promise<Record<string, string>> {
    const bytes = new Uint8Array(await zip.arrayBuffer());
    const view = new DataView(bytes.buffer);
    const end = bytes.length - 22;
    expect(view.getUint32(end, true)).toBe(0x06054b50);
    const files: Record<string, string> = {};
    let at = view.getUint32(end + 16, true);
    for (let i = 0; i < view.getUint16(end + 10, true); i++) {
      expect(view.getUint32(at, true)).toBe(0x02014b50);
      const packed = view.getUint32(at + 20, true);
      const nameLength = view.getUint16(at + 28, true);
      const local = view.getUint32(at + 42, true);
      expect(view.getUint32(local, true)).toBe(0x04034b50);
      expect(view.getUint32(local + 14, true)).toBe(view.getUint32(at + 16, true));
      const name = new TextDecoder().decode(bytes.slice(at + 46, at + 46 + nameLength));
      const data = bytes.slice(local + 30 + nameLength, local + 30 + nameLength + packed);
      files[name] = await new Response(new Blob([data]).stream().pipeThrough(new DecompressionStream('deflate-raw'))).text();
      at += 46 + nameLength;
    }
    expect(at).toBe(end);
    return files;
  }

  it('keeps every path and content, an empty file and an Arabic name included', async () => {
    const zip = await zipFolder([file('shop/a.js', 'one'), file('shop/empty', ''), file('shop/متجر.txt', 'مرحبا')], 1_000_000);

    expect(await unzip(zip)).toEqual({ 'shop/a.js': 'one', 'shop/empty': '', 'shop/متجر.txt': 'مرحبا' });
  });

  it('writes the checksum zip readers verify', async () => {
    const zip = await zipFolder([file('a', '123456789')], 1_000_000);

    // 0xCBF43926 is the published CRC-32 check value for "123456789".
    expect(new DataView(await zip.arrayBuffer()).getUint32(14, true)).toBe(0xcbf43926);
  });

  it('refuses an empty folder and one that is too large, in words', async () => {
    await expectAsync(zipFolder([], 10)).toBeRejectedWithError(FolderZipError, /no project files/);
    await expectAsync(zipFolder([file('a', 'x')], 5)).toBeRejectedWithError(FolderZipError, /larger than/);
  });
});

describe('projectFiles', () => {
  it('leaves installed packages and history behind', () => {
    const at = (path: string) => Object.defineProperty(new File(['x'], 'x'), 'webkitRelativePath', { value: path });

    expect(projectFiles([at('shop/index.js'), at('shop/node_modules/a/index.js'), at('shop/.git/HEAD')]).map(f => f.path))
      .toEqual(['shop/index.js']);
  });
});

describe('uploadIdOf', () => {
  it('tells an uploaded project from a GitHub repository', () => {
    expect(uploadIdOf('_uploads/abc')).toBe('abc');
    expect(uploadIdOf('acme/shop')).toBeNull();
    expect(uploadIdOf(undefined)).toBeNull();
  });
});
