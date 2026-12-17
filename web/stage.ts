import { appendFileSync, cpSync, readFileSync } from 'node:fs';

cpSync('dist/vite', 'vite/dist', { recursive: true });
cpSync('dist/mixed', 'mixed/dist', { recursive: true });

// Keep the TypeBox notice with the runtime embedded in the desktop host.
const notice = readFileSync('node_modules/typebox/license', 'utf8');
appendFileSync('dist/runtime/bridge.js', `\n/*!\n${notice}\n*/\n`);
