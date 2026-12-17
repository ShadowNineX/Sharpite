import { spawnSync } from 'node:child_process';
import { mkdtempDisposable, readFile, writeFile } from 'node:fs/promises';
import os from 'node:os';
import path from 'node:path';
import { fileURLToPath } from 'node:url';
import { describe, expect, it, onTestFinished } from 'vitest';
import obfuscate from './index.ts';

const source = `
export const publicName = 'exported';
export function calculate(input) {
  const value = input + 1;
  const object = { value, fixed: value };
  function inner(value) { const result = value * 2; return result; }
  return [object.value, object.fixed, inner(value), publicName];
}
`;

const cli = fileURLToPath(new URL('../dist/obfuscate/transform.js', import.meta.url));

async function calculate(script: string) {
  const url = 'data:text/javascript;base64,' + Buffer.from(script).toString('base64');
  const module: { calculate(input: number): unknown } = await import(/* @vite-ignore */ url);
  return module.calculate(4);
}

describe('obfuscate', () => {
  it('renames locals while preserving exports, shorthand keys and nested scopes', async () => {
    const output = obfuscate(source, 'fixture.js');
    expect(output).not.toContain('const value =');
    expect(output).toContain('export function calculate');
    expect(output).toContain('fixed:');
    expect(await calculate(output)).toEqual([5, 5, 10, 'exported']);
  });

  it('keeps names visible to eval intact', () => {
    const script = 'function f() { const value = 2; return eval("value"); }';
    expect(obfuscate(script)).toBe(script);
  });

  it('keeps script globals, legal notices, function names and public properties', () => {
    const script = '/*! Notice */ function exposed(longParameter) { return { longParameter }; }';
    const result = obfuscate(script);
    expect(result).toContain('/*! Notice */');
    expect(result).toContain('function exposed(');
    expect(result).toContain('longParameter:');
    expect(result).not.toContain('exposed(longParameter)');
  });

  it('rejects invalid JavaScript', () => {
    expect(() => obfuscate('function {')).toThrow(/invalid JavaScript/);
  });
});

async function createFixtureDirectory() {
  const directory = await mkdtempDisposable(path.join(os.tmpdir(), 'sharpite-obfuscate-'));
  onTestFinished(() => directory.remove());
  return directory.path;
}

describe('obfuscation CLI', () => {
  it('writes an executable module and preserves the input file', async () => {
    const dir = await createFixtureDirectory();
    const input = path.join(dir, 'input.js');
    const output = path.join(dir, 'output.js');
    await writeFile(input, source);
    const run = spawnSync(process.execPath, [cli, input, output], { encoding: 'utf8' });
    expect(run.status, run.stderr).toBe(0);
    expect(await calculate(await readFile(output, 'utf8'))).toEqual(await calculate(source));
    expect(await readFile(input, 'utf8')).toBe(source);
  });

  it('refuses to overwrite the input', () => {
    const run = spawnSync(process.execPath, [cli, 'input.js', 'input.js'], { encoding: 'utf8' });
    expect(run.status).toBe(1);
    expect(run.stderr).toContain('paths must differ');
  });

  it('explains how to fix a missing Rolldown dependency', async () => {
    const dir = await createFixtureDirectory();
    await writeFile(path.join(dir, 'input.js'), source);
    const run = spawnSync(process.execPath, [cli, 'input.js', 'output.js'], {
      cwd: dir,
      encoding: 'utf8',
    });
    expect(run.status).toBe(1);
    expect(run.stderr).toMatch(/requires Rolldown/);
  });
});
