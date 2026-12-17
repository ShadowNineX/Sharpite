import { readFile } from 'node:fs/promises';
import { join } from 'node:path';
import type { Plugin } from 'vite';

const modulePath = '_framework/sharpite.razor-interop.js';
const moduleFile = new URL('./interop.js', import.meta.url);

/** Supplies the local WebView boot script and shared interop module for a Razor + Vite page. */
export default function razorInterop(): Plugin {
  let serve = false;
  return {
    name: 'sharpite-razor-interop',
    configResolved(config) {
      serve = config.command === 'serve';
    },
    transformIndexHtml() {
      return [{
        tag: 'script', injectTo: 'head-prepend',
        attrs: { src: '/_framework/blazor.webview.js', autostart: 'false' }
      }];
    },
    async buildStart() {
      if (!serve) this.emitFile({ type: 'asset', fileName: modulePath, source: await readFile(moduleFile) });
    },
    configureServer(server) {
      const dir = process.env.SHARPITE_BINDINGS;
      if (!dir) throw new Error('Launch the Razor Interop frontend through dotnet run or sharpite dev.');
      server.middlewares.use(async (req, res, next) => {
        try {
          const path = req.url?.split('?')[0];
          if (path === '/_framework/blazor.modules.json') {
            res.setHeader('Content-Type', 'application/json');
            return res.end('[]');
          }
          if (path !== '/' + modulePath && path !== '/_framework/blazor.webview.js') return next();
          const source = await readFile(path === '/' + modulePath ? moduleFile : join(dir, 'blazor.webview.js'));
          res.setHeader('Content-Type', 'text/javascript');
          res.end(source);
        } catch (error) {
          next(error);
        }
      });
    }
  };
}
