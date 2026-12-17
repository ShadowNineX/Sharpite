import { defineConfig } from 'vite';
import sharpite from '@sharpite/vite';
import { svelte } from '@sveltejs/vite-plugin-svelte';

export default defineConfig({ plugins: [sharpite(), svelte()] });
