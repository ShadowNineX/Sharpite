import { defineConfig } from 'vite';
import sharpite from '@sharpite/vite';
import vue from '@vitejs/plugin-vue';

export default defineConfig({ plugins: [sharpite(), vue()] });
