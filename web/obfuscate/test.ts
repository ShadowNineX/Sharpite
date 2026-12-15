import assert from 'node:assert/strict';
import { spawnSync } from 'node:child_process';
import { mkdtemp, readFile, writeFile } from 'node:fs/promises';
import os from 'node:os';
import path from 'node:path';
import { fileURLToPath } from 'node:url';
import obfuscate from './index.js';

const source = `
export const publicName = 'exported';
export function calculate(input) {
  const value = input + 1;
  const object = { value, fixed: value };
  function inner(value) { const result = value * 2; return result; }
  return [object.value, object.fixed, inner(value), publicName];
}
`;
const output = obfuscate(source, 'fixture.js');
assert.notEqual(output, source);
assert.match(output, /export function calculate/);
const load = (text: string): Promise<{ calculate(input: number): unknown }> => import('data:text/javascript;base64,' + Buffer.from(text).toString('base64'));
assert.deepEqual((await load(output)).calculate(4), (await load(source)).calculate(4));
assert.match(output, /fixed:/);
assert.equal(obfuscate('function f() { const value = 2; return eval("value"); }'), 'function f() { const value = 2; return eval("value"); }');
assert.throws(() => obfuscate('function {'), /invalid JavaScript/);

const dir = await mkdtemp(path.join(os.tmpdir(), 'sharpite-obfuscate-'));
const input = path.join(dir, 'input.js');
const result = path.join(dir, 'output.js');
await writeFile(input, source);
const cli = fileURLToPath(new URL('./transform.js', import.meta.url));
const run = spawnSync(process.execPath, [cli, input, result], { cwd: process.cwd(), encoding: 'utf8' });
assert.equal(run.status, 0, run.stderr);
assert.deepEqual((await load(await readFile(result, 'utf8'))).calculate(4), (await load(source)).calculate(4));
assert.notEqual(spawnSync(process.execPath, [cli, input, input], { cwd: process.cwd() }).status, 0);
const missingProvider = spawnSync(process.execPath, [cli, input, result], { cwd: dir, encoding: 'utf8' });
assert.notEqual(missingProvider.status, 0);
assert.match(missingProvider.stderr, /requires TypeScript/);
console.log('Obfuscator tests passed.');
