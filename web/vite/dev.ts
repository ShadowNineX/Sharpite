import { createRequire } from 'node:module';
import path from 'node:path';
import { pathToFileURL } from 'node:url';
import net from 'node:net';

const token = process.env.SHARPITE_DEV_TOKEN;
if (!token || /\s/.test(token)) throw new Error('A nonempty SHARPITE_DEV_TOKEN without whitespace is required.');
const require = createRequire(path.join(process.cwd(), 'package.json'));
const vite: typeof import('vite') = await import(pathToFileURL(require.resolve('vite')).href);
const port = await new Promise<number>((resolve, reject) => {
  const probe = net.createServer();
  probe.once('error', reject);
  probe.listen(0, '127.0.0.1', () => {
    const address = probe.address();
    if (!address || typeof address === 'string') { probe.close(); reject(new Error('Could not reserve a TCP port.')); return; }
    const port = address.port;
    probe.close(error => error ? reject(error) : resolve(port));
  });
});
// Keep stdout reserved for the single readiness record.
const logger = vite.createLogger('info', { allowClearScreen: false });
for (const name of ['info', 'warn', 'warnOnce', 'error'] as const) {
  logger[name] = (message: string): void => { process.stderr.write(String(message).split(token).join('[redacted]') + '\n'); };
}
const server = await vite.createServer({
  customLogger: logger,
  server: { host: '127.0.0.1', port, strictPort: true },
  plugins: [{
    name: 'sharpite-dev-websocket',
    config(config) {
      const ws = config.server?.ws;
      const hmr = config.server?.hmr;
      if (ws === false || hmr === false) return;
      const legacy = typeof hmr === 'object' ? hmr : undefined;
      // The HTTP client may be behind Sharpite's virtual asset origin.
      // Connect the HMR socket directly to Vite's listener in either mode.
      const socket = {
        protocol: ws?.protocol ?? legacy?.protocol ?? 'ws',
        host: ws?.host ?? legacy?.host ?? '127.0.0.1',
        clientPort: ws?.clientPort ?? legacy?.clientPort ?? ws?.port ?? legacy?.port ?? port,
      };
      return { server: vite.version.startsWith('7.') ? { hmr: socket } : { ws: socket } };
    },
  }],
});
await server.listen();
const address = server.httpServer?.address();
if (!address || typeof address === 'string') throw new Error('Vite did not open a TCP listener.');
process.stdout.write(`SHARPITE_READY http://127.0.0.1:${address.port}/ ${token}\n`);
for (const signal of ['SIGINT', 'SIGTERM']) process.on(signal, async () => { await server.close(); process.exit(0); });
