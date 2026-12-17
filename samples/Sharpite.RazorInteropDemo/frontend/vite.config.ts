import { defineConfig } from 'vite';
import { svelte } from '@sveltejs/vite-plugin-svelte';
import sharpite from '@sharpite/vite';
import razorInterop from '@sharpite/razor-interop/vite';
import { navigationProbe } from './navigation-probe';

export default defineConfig({
  plugins: [sharpite(), razorInterop(), svelte(), navigationProbe()]
});
