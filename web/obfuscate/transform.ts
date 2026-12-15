import { readFile, writeFile } from 'node:fs/promises';
import path from 'node:path';
import obfuscate from './index.js';

const [input, output, ...extra] = process.argv.slice(2);
if (!input || !output || extra.length || path.resolve(input) === path.resolve(output)) {
  console.error('Usage: node transform.js <input.js> <output.js> (paths must differ)');
  process.exitCode = 1;
} else {
  try {
    const source = await readFile(input, 'utf8');
    const result = obfuscate(source, input);
    await writeFile(output, result, 'utf8');
  } catch (error) {
    console.error(`JavaScript obfuscation failed: ${error instanceof Error ? error.message : String(error)}`);
    process.exitCode = 1;
  }
}
