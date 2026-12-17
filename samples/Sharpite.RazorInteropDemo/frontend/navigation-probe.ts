import { createServer } from 'node:http';
import { once } from 'node:events';
import type { Plugin } from 'vite';

// Use a second loopback port to exercise a real origin change. No external
// network, test certificates or Chromium security overrides are required.
export function navigationProbe(): Plugin {
  return {
    name: 'sharpite-navigation-probe',
    apply: 'serve',
    async configureServer(server) {
      if (process.env.SHARPITE_TEST_NAVIGATION !== '1') return;
      let redirects = 0;
      let arrivals = 0;
      const destination = createServer((_request, response) => {
        arrivals++;
        response.end('Unexpected cross-origin request');
      });
      destination.listen(0, '127.0.0.1');
      await once(destination, 'listening');
      server.httpServer!.once('close', () => destination.close());
      const address = destination.address();
      if (!address || typeof address === 'string') throw new Error('Missing loopback listener');
      const target = 'http://127.0.0.1:' + address.port + '/untrusted';

      server.middlewares.use((request, response, next) => {
        if (request.url === '/__probe/redirect') {
          redirects++;
          response.writeHead(302, { Location: target, 'Cache-Control': 'no-store' });
          response.end();
        } else if (request.url === '/__probe/status') {
          response.writeHead(200, { 'Content-Type': 'application/json', 'Cache-Control': 'no-store' });
          response.end(JSON.stringify({ redirects, arrivals, target }));
        } else next();
      });
    }
  };
}
