import { cpSync } from 'node:fs';

cpSync('dist/vite', 'vite/dist', { recursive: true });
