import { defineConfig } from 'astro/config';

export default defineConfig({
  base: process.env.SHARPITE_DOCS_BASE || '/',
  trailingSlash: 'always',
  markdown: { shikiConfig: { theme: 'github-dark' } }
});
