import { defineConfig } from 'vite';
import sharpite from '@sharpite/vite';
import react from '@vitejs/plugin-react';

export default defineConfig({ plugins: [sharpite(), react()] });
