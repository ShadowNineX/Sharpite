import { createRequire } from 'node:module';
import path from 'node:path';
import type * as TypeScript from 'typescript';

// Resolve the optional compiler from the application's frontend, not this package.
function loadCompiler(): typeof TypeScript {
  try {
    return createRequire(path.join(process.cwd(), 'package.json'))('typescript') as typeof TypeScript;
  } catch (error) {
    throw new Error('JavaScript obfuscation requires TypeScript in the frontend project.', { cause: error });
  }
}

/** Rename local variables within functions, preserving the public module interface. */
export default function obfuscate(source: string, filename = 'input.js'): string {
  if (typeof source !== 'string') throw new TypeError('Expected JavaScript source text.');
  const ts = loadCompiler();
  const file = path.resolve(filename);
  const options = { allowJs: true, checkJs: false, target: ts.ScriptTarget.Latest, module: ts.ModuleKind.ESNext, noResolve: true };
  const snapshot = ts.ScriptSnapshot.fromString(source);
  const host: TypeScript.LanguageServiceHost = {
    getScriptFileNames: () => [file],
    getScriptVersion: () => '0',
    getScriptSnapshot: name => path.resolve(name) === file ? snapshot : undefined,
    getCurrentDirectory: () => process.cwd(),
    getCompilationSettings: () => options,
    getDefaultLibFileName: () => '',
    fileExists: name => path.resolve(name) === file,
    readFile: name => path.resolve(name) === file ? source : undefined,
    readDirectory: () => [],
  };
  const service = ts.createLanguageService(host);
  try {
    const tree = service.getProgram()?.getSourceFile(file);
    if (!tree) throw new Error('Cannot load JavaScript source for obfuscation.');
    const diagnostics = service.getSyntacticDiagnostics(file);
    if (diagnostics.length) throw new Error(`Cannot obfuscate invalid JavaScript: ${ts.flattenDiagnosticMessageText(diagnostics[0].messageText, '\n')}`);
    let dynamicScope = false;
    const declarations: TypeScript.Identifier[] = [];
    const identifiers = new Set<string>();
    function visit(node: TypeScript.Node, inFunction = false): void {
      if (ts.isWithStatement(node) || (ts.isIdentifier(node) && node.text === 'eval')) dynamicScope = true;
      if (ts.isIdentifier(node)) identifiers.add(node.text);
      if (inFunction && ts.isVariableDeclaration(node) && ts.isIdentifier(node.name)) declarations.push(node.name);
      ts.forEachChild(node, child => visit(child, inFunction || ts.isFunctionLike(node)));
    }
    visit(tree);
    // Dynamic scope can access lexical names as strings; conservatively keep the file intact.
    if (dynamicScope) return source;
    const changes: { start: number; length: number; text: string }[] = [];
    const renamed = new Set<number>();
    let next = 0;
    for (const declaration of declarations) {
      const position = declaration.getStart(tree);
      if (renamed.has(position)) continue;
      const locations = service.findRenameLocations(file, position, false, false, true);
      if (!locations?.length || locations.some(location => path.resolve(location.fileName) !== file)) continue;
      let replacement;
      do { replacement = `__sp${next++}`; } while (identifiers.has(replacement));
      identifiers.add(replacement);
      for (const location of locations) {
        const { start, length } = location.textSpan;
        renamed.add(start);
        changes.push({ start, length, text: (location.prefixText ?? '') + replacement + (location.suffixText ?? '') });
      }
    }
    changes.sort((a, b) => b.start - a.start);
    for (let i = 1; i < changes.length; i++) {
      if (changes[i].start + changes[i].length > changes[i - 1].start) throw new Error('Overlapping rename locations; refusing to transform.');
    }
    let result = source;
    for (const change of changes) result = result.slice(0, change.start) + change.text + result.slice(change.start + change.length);
    return result;
  } finally {
    service.dispose();
  }
}
