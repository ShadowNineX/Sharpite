import type { MarkdownInstance } from 'astro';
import { statSync } from 'node:fs';
import { join } from 'node:path';

export const repository = 'https://github.com/ShadowNineX/Sharpite';
export const base = import.meta.env.BASE_URL.replace(/\/$/, '');
export const href = (slug: string) => slug === 'index' ? base + '/' : base + '/' + slug + '/';

const groups = {
  'Get started': {
    index: 'Quick start',
    development: 'Your first app',
    building: 'Build from source',
    nuget: 'NuGet packages',
    testing: 'Testing',
    contributing: 'Contributing'
  },
  'Build desktop apps': {
    'desktop-api': 'Desktop APIs',
    activation: 'Activation and deep links',
    'razor-interop': 'Razor Interop',
    chromium: 'Bundled Chromium',
    tooling: 'Development tools'
  },
  'Project reference': {
    implementation: 'Platform coverage',
    'desktop-review': 'Reliability checks',
    architecture: 'Technical design',
    plan: 'Product plan',
    roadmap: 'Roadmap'
  }
};

const files = import.meta.glob<MarkdownInstance<Record<string, unknown>>>('../*.md', { eager: true });
export const sections = Object.entries(groups).map(([name, pages]) => ({
  name,
  pages: Object.entries(pages).map(([slug, label]) => {
    const file = files['../' + slug + '.md'];
    if (!file) throw new Error('Missing guide ' + slug + '.md');
    const headings = file.getHeadings();
    const title = headings.find(h => h.depth === 1)?.text;
    if (!title) throw new Error('Missing H1 in ' + slug + '.md');
    return { slug, label, title, headings, file, url: href(slug) };
  })
}));
export const guides = sections.flatMap(section => section.pages);

// Keep the Markdown readable on GitHub. Resolve relative links only for the site.
export function siteLinks(html: string): string {
  return html.replace(/<a href="([^"]+)"/g, (original, path: string) => {
    if (path.startsWith('../')) {
      const file = path.slice(3);
      const kind = statSync(join('..', file.split('#')[0])).isDirectory() ? 'tree' : 'blob';
      return '<a href="' + repository + '/' + kind + '/main/' + file + '"';
    }
    const local = /^(?:\.\/)?([\w-]+)\.md(#.*)?$/.exec(path);
    if (!local) return original;
    return '<a href="' + href(local[1]) + (local[2] ?? '') + '"';
  });
}
