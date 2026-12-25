import { readFile } from 'node:fs/promises';
import path from 'node:path';
import { pathToFileURL } from 'node:url';
import type { Plugin } from 'vite';

const publicId = '@sharpite/bindings';
const virtualId = '\0sharpite:bindings';

type Obfuscator = (code: string, file: string) => string | Promise<string>;

export interface SharpiteOptions {
  /** Root-relative Vite module for app tests. Only loaded by a Debug automation build. */
  automationEntry?: string;
}

export default function sharpite(options: SharpiteOptions = {}): Plugin {
  let bindings: string;
  let root: string;
  let obfuscator: Obfuscator | undefined;
  let automation: string | undefined;
  return {
    name: 'sharpite-bindings',
    enforce: 'post',
    async configResolved(config) {
      root = config.root;
      if (!process.env.SHARPITE_BINDINGS || !path.isAbsolute(process.env.SHARPITE_BINDINGS)) {
        throw new Error('SHARPITE_BINDINGS must name the absolute generated bindings directory.');
      }
      bindings = path.resolve(process.env.SHARPITE_BINDINGS, 'bindings.js');
      if (config.command === 'build' && process.env.SHARPITE_AUTOMATION_BUILD?.toLowerCase() === 'true') {
        automation = options.automationEntry;
        if (automation !== undefined && (!/^\/[\w./-]+\.[cm]?[jt]s$/.test(automation) ||
            automation.includes('//') || automation.split('/').includes('..'))) {
          throw new Error('Use a root-relative automation module such as /test/automation.js.');
        }
      } else automation = undefined;
      if (config.command === 'build' && process.env.SHARPITE_OBFUSCATE === 'true') {
        const provider = process.env.SHARPITE_OBFUSCATOR_MODULE;
        if (!provider || !path.isAbsolute(provider)) throw new Error('SHARPITE_OBFUSCATOR_MODULE must name an installed provider by absolute path.');
        const module = await import(pathToFileURL(provider).href);
        obfuscator = module.default;
        if (typeof obfuscator !== 'function') throw new Error('The obfuscator provider must export a default function.');
      }
    },
    resolveId(id) { if (id === publicId) return virtualId; },
    transformIndexHtml: {
      order: 'pre',
      handler() {
        if (automation) return [{ tag: 'script', attrs: { type: 'module', src: automation }, injectTo: 'body' }];
      },
    },
    async load(id) {
      if (id !== virtualId) return;
      this.addWatchFile(bindings);
      return await readFile(bindings, 'utf8');
    },
    configureServer(server) {
      server.middlewares.use((_req, res, next) => {
        res.setHeader('Content-Security-Policy', "frame-src 'none'; child-src 'none'; object-src 'none'; frame-ancestors 'none'");
        next();
      });
      server.watcher.add(bindings);
      server.watcher.on('change', file => {
        if (path.resolve(file) !== bindings) return;
        const module = server.moduleGraph.getModuleById(virtualId);
        if (module) server.moduleGraph.invalidateModule(module);
        server.ws.send({ type: 'full-reload' });
      });
    },
    async transform(code, id) {
      const file = id.split('?')[0];
      const relative = path.relative(root, file);
      if (!obfuscator || !path.isAbsolute(file) || relative.startsWith('..') || path.isAbsolute(relative) || relative.split(path.sep).includes('node_modules') || !/\.[cm]?[jt]sx?$/.test(file)) return;
      const result = await obfuscator(code, file);
      if (typeof result !== 'string') throw new Error('The obfuscator provider must return JavaScript source.');
      return { code: result, map: null };
    }
  };
}
