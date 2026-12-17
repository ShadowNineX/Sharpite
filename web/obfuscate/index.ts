import { createRequire } from 'node:module';
import path from 'node:path';
import type { minifySync } from 'rolldown/utils';

function loadMinifier(): typeof minifySync {
  // The host ships this script. The frontend owns the platform-specific build tool.
  const require = createRequire(path.join(process.cwd(), 'package.json'));
  try {
    return (require('rolldown/utils') as typeof import('rolldown/utils')).minifySync;
  } catch (error) {
    throw new Error(`JavaScript obfuscation requires Rolldown. Run bun add -d rolldown in ${process.cwd()}.`, { cause: error });
  }
}

/** Rename local bindings without changing module exports, property names or top-level script globals. */
export default function obfuscate(source: string, filename = 'input.js'): string {
  if (typeof source !== 'string') throw new TypeError('Expected JavaScript source text.');
  const result = loadMinifier()(filename, source, {
    compress: false,
    mangle: { toplevel: false, keepNames: true },
    codegen: { removeWhitespace: false, legalComments: 'inline' },
  });
  const errors = result.errors.filter(error => error.severity === 'Error');
  if (errors.length) throw new Error('Cannot obfuscate invalid JavaScript: ' + errors[0].message);
  // Dynamic lookup can observe lexical names, so keep these files verbatim.
  return /\b(?:eval|with)\b/.test(source) ? source : result.code;
}
