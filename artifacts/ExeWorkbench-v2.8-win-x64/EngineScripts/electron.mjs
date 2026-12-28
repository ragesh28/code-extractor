import { createReadStream } from 'node:fs';
import { mkdir, stat, writeFile } from 'node:fs/promises';
import { createRequire } from 'node:module';
import path from 'node:path';
import { pathToFileURL } from 'node:url';

const [engineRoot, operation, source, destination] = process.argv.slice(2);
const require = createRequire(path.join(engineRoot, 'package.json'));
if (operation === 'format') {
  const prettier = require('prettier');
  let sourceText = '';
  for await (const chunk of createReadStream(source, { encoding: 'utf8' })) {
    sourceText += chunk;
    if (sourceText.length > 16 * 1024 * 1024) throw new Error('The file exceeds the 16 MiB formatting limit.');
  }
  const formatted = await prettier.format(sourceText, { filepath: source });
  if (Buffer.byteLength(formatted) > 16 * 1024 * 1024) throw new Error('The formatted file exceeds the editor limit.');
  await writeFile(destination, formatted, { flag: 'wx' });
} else if (operation === 'extract') {
  const asar = await import(pathToFileURL(require.resolve('@electron/asar')).href);
  const archive = await stat(source);
  const header = asar.getRawHeader(source);
  let bytes = 0;
  let count = 0;
  let skipped = 0;
  for (const member of asar.listPackage(source)) {
    const name = member.slice(1);
    const parts = name.split(path.sep);
    if (parts.some(part => !part || /^\.{1,2}$|[. ]$|[<>:"/\\|?*\u0000-\u001f]/u.test(part) ||
        /^(con|prn|aux|nul|conin\$|conout\$|com[1-9¹²³]|lpt[1-9¹²³])\s*(?:\.|$)/iu.test(part))) {
      skipped++;
      continue;
    }
    const entry = asar.statFile(source, name, false);
    if ('files' in entry) continue;
    const offset = Number(entry.offset);
    if ('link' in entry || entry.unpacked || !Number.isSafeInteger(entry.size) || entry.size < 0 ||
        !Number.isSafeInteger(offset) || offset < 0 || 8 + header.headerSize + offset + entry.size > archive.size ||
        entry.size > 512 * 1024 * 1024 || count >= 15000 || bytes + entry.size > 1024 * 1024 * 1024) {
      skipped++;
      continue;
    }
    const output = path.join(destination, ...parts);
    await mkdir(path.dirname(output), { recursive: true });
    try {
      await writeFile(output, asar.extractFile(source, name, false), { flag: 'wx' });
    } catch (error) {
      if (error.code !== 'EEXIST') throw error;
      skipped++;
      continue;
    }
    bytes += entry.size;
    count++;
  }
  console.log(JSON.stringify({ count, bytes, skipped }));
} else {
  throw new Error('Unknown Electron operation.');
}
