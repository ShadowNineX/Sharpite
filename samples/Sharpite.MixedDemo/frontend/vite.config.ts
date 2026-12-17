import { defineConfig } from 'vite';
import { svelte } from '@sveltejs/vite-plugin-svelte';
import sharpite from '@sharpite/vite';
import mixed from '@sharpite/mixed/vite';
import { navigationProbe } from './navigation-probe';

export default defineConfig({
  esbuild: { jsx: 'automatic' },
  plugins: [sharpite(), mixed(), svelte(), navigationProbe()]
});
