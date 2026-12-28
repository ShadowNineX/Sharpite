import type { MarkdownInstance } from 'astro';
import { statSync } from 'node:fs';
import { join, posix } from 'node:path';
import { packageVersion } from '../scripts/version';

export const repository = 'https://github.com/ShadowNineX/Sharpite';
export const base = import.meta.env.BASE_URL.replace(/\/$/, '');
export const href = (slug: string) => slug === 'index' ? base + '/' : base + '/' + slug + '/';

const groups = {
  'Get started': {
    index: 'Quick start',
    security: 'Security',
    development: 'Your first app',
    nuget: 'NuGet packages',
    tooling: 'Development tools',
    'cli-matches': 'Declarative app CLI',
    'build-hooks': 'Build and development hooks',
    automation: 'Desktop app tests'
  },
  'Build desktop apps': {
    bindings: 'C# and JavaScript',
    'desktop-api': 'Desktop APIs',
    'desktop-paths': 'Desktop paths',
    'file-metadata': 'File information',
    'shell-profiles': 'Shell launch profiles',
    'desktop-plugins': 'Desktop plugins',
    'http-options': 'HTTP request options',
    'log-destinations': 'File log destinations',
    'store-codecs': 'Store codecs',
    vault: 'Secret vaults',
    'binding-policy': 'Binding authorization',
    'ipc-isolation': 'Isolate IPC messages',
    database: 'Database execute results',
    'window-state': 'Window state policies',
    'owned-windows': 'Owned windows',
    'window-input': 'Window input and focus',
    notifications: 'Interactive notifications',
    'macos-binary': 'Binary transfers on macOS',
    'macos-login': 'macOS login items',
    'persisted-scopes': 'Saved file permissions',
    localhost: 'Localhost assets',
    server: 'Headless server',
    activation: 'Activation and deep links',
    razor: 'Interactive Razor',
    'razor-interop': 'Razor Interop',
    chromium: 'Bundled Chromium'
  },
  'Build mobile apps': {
    'native-mobile-plugins': 'Native plugins'
  },
  'Ship your app': {
    icons: 'Application icons',
    implementation: 'Platform support',
    publishing: 'Publish an app',
    'macos-universal': 'Universal macOS apps',
    'macos-signing': 'Sign macOS packages',
    'macos-app-store': 'Package for the macOS App Store',
    flatpak: 'Flatpak',
    snapcraft: 'Snapcraft'
  }
};

const files = import.meta.glob<MarkdownInstance<Record<string, unknown>>>('./content/*/*.md', { eager: true });
const sources = new Map<string, string>();
for (const path of Object.keys(files)) {
  const slug = posix.basename(path, '.md');
  if (sources.has(slug)) throw new Error('Duplicate guide slug ' + slug);
  sources.set(slug, path);
}
export const sections = Object.entries(groups).map(([name, pages]) => ({
  name,
  pages: Object.entries(pages).map(([slug, label]) => {
    const path = sources.get(slug);
    if (!path) throw new Error('Missing guide ' + slug + '.md');
    const file = files[path];
    const headings = file.getHeadings();
    const title = headings.find(h => h.depth === 1)?.text;
    if (!title) throw new Error('Missing H1 in ' + slug + '.md');
    const content = async () => (await file.compiledContent()).replaceAll('SHARPITE_VERSION', packageVersion);
    return { slug, label, title, headings, content, url: href(slug), source: posix.join('docs/src', path) };
  })
}));
export const guides = sections.flatMap(section => section.pages);

// Keep the Markdown readable on GitHub. Resolve relative links only for the site.
export function siteLinks(html: string, source: string): string {
  return html.replace(/<a href="([^"]+)"/g, (original, path: string) => {
    if (/^(?:[\w+.-]+:|#|\/)/.test(path)) return original;
    const [file, fragment] = path.split('#');
    const target = posix.join(posix.dirname(source), file);
    if (target.startsWith('../')) throw new Error('Link leaves repository: ' + path);
    const guide = guides.find(page => page.source === target);
    const hash = fragment ? '#' + fragment : '';
    if (guide) return '<a href="' + guide.url + hash + '"';
    const kind = statSync(join('..', target)).isDirectory() ? 'tree' : 'blob';
    return '<a href="' + repository + '/' + kind + '/main/' + target + hash + '"';
  });
}
