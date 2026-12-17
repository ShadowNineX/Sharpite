import { defineConfig } from 'astro/config';

// Preserve shared links while keeping project notes out of the app guides.
const archive = 'https://github.com/ShadowNineX/Sharpite/blob/main/docs/';

export default defineConfig({
  base: process.env.SHARPITE_DOCS_BASE || '/',
  trailingSlash: 'always',
  redirects: {
    '/building': archive + 'contributors/building.md',
    '/contributing': archive + 'contributors/contributing.md',
    '/testing': archive + 'contributors/testing.md',
    '/architecture': archive + 'ai/architecture.md',
    '/plan': archive + 'ai/plan.md',
    '/roadmap': archive + 'ai/roadmap.md',
    '/desktop-review': archive + 'ai/desktop-review.md'
  },
  markdown: { shikiConfig: { theme: 'github-dark' } }
});
