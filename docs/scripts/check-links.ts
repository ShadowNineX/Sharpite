import { existsSync, readFileSync, readdirSync } from 'node:fs';
import { basename, dirname, join } from 'node:path';
import { packageVersion } from './version';

const base = (process.env.SHARPITE_DOCS_BASE || '/').replace(/\/$/, '') + '/';
const dist = 'dist';
const origin = 'https://docs.invalid';
const errors = new Set<string>();
const pages = new Map<string, string>();

for (const file of readdirSync('src/content', { recursive: true, encoding: 'utf8' }).filter(file => file.endsWith('.md'))) {
  const markdown = readFileSync(join('src/content', file), 'utf8');
  // Only check install pins. Keep historical release notes and minimum versions intact.
  for (const [, pin] of markdown.matchAll(/(?:Sharpite(?:\.Cli|\.Templates)@|@sharpite\/[\w-]+@|Include="Sharpite[.\w-]*" Version="|Sharpite\.Cli --version )([\w.+-]+)/g)) {
    if (pin !== 'SHARPITE_VERSION') errors.add(file + ' hardcodes a package version ' + pin);
  }
  const name = basename(file);
  const slug = name === 'index.md' ? '' : name.slice(0, -3) + '/';
  const page = readFileSync(join(dist, slug, 'index.html'), 'utf8');
  if (page.includes('SHARPITE_VERSION') || (markdown.includes('SHARPITE_VERSION') && !page.includes(packageVersion))) {
    errors.add('Incorrect package version in ' + file);
  }
  pages.set(base + slug, page);
  if (!page.includes('<article>') || !page.includes('<h1 ')) errors.add('Empty page for ' + name);
  if (!page.includes('/blob/main/docs/src/content/' + file.replaceAll('\\', '/'))) errors.add('Wrong source for ' + name);
}
// NuGet renders inline HTML literally. Check the same Markdown that ships in the packages.
const readme = readFileSync('../README.md', 'utf8');
if (/<img\b/i.test(readme)) errors.add('Use Markdown images in README.md for NuGet.org');
for (const [, src] of readme.matchAll(/!\[[^\]]*\]\(([^)]+)\)/g)) {
  const url = new URL(src);
  const asset = /^\/ShadowNineX\/Sharpite\/main\/(.+)$/.exec(url.pathname)?.[1];
  if (url.hostname === 'raw.githubusercontent.com' && asset && !existsSync(join('..', asset))) {
    errors.add('Missing README image ' + asset);
  }
}

// Check links in the Markdown that lives outside the app guides.
for (const folder of ['ai', 'contributors', 'releases']) {
  for (const name of readdirSync(folder).filter(file => file.endsWith('.md'))) {
    const doc = join(folder, name);
    for (const [, path] of readFileSync(doc, 'utf8').matchAll(/\]\(([^)#\s]+)(?:#[^)]*)?\)/g)) {
      if (!path.includes(':') && !existsSync(join(dirname(doc), path))) errors.add(doc + ' links to missing file ' + path);
    }
  }
}
function check(from: string, value: string) {
  const url = new URL(value, origin + from);
  const target = decodeURIComponent(url.pathname);
  if (url.origin === 'https://github.com') {
    const file = /^\/ShadowNineX\/Sharpite\/(?:blob|tree)\/main\/(.*)/.exec(target)?.[1];
    if (file && !existsSync(join('..', file))) errors.add('Missing repository path ' + file);
  }
  if (url.origin !== origin) return;
  const html = pages.get(target);
  if (html) {
    const id = decodeURIComponent(url.hash.slice(1));
    if (id && !html.includes('id="' + id + '"')) errors.add(from + ' links to missing section ' + value);
  } else if (!target.startsWith(base) || !existsSync(join(dist, target.slice(base.length)))) {
    errors.add(from + ' links to missing resource ' + value);
  }
}

for (const [, path] of readme.matchAll(/\]\(https:\/\/shadowninex\.github\.io\/Sharpite\/([^)]*)\)/g)) {
  check(base, base + path);
}
for (const [url, html] of pages) {
  for (const match of html.matchAll(/<(?:a|link|script|img|dialog)\s[^>]*?\b(?:src|href|data-index)="([^"]+)"/g)) {
    check(url, match[1]);
  }
}
const index: { href: string; text: string }[] = JSON.parse(readFileSync(join(dist, 'search.json'), 'utf8'));
for (const entry of index) {
  if (entry.text.includes('SHARPITE_VERSION')) errors.add('Unresolved package version in search index');
  const url = new URL(entry.href, origin + base);
  if (!pages.has(url.pathname)) errors.add('Unexpected search target ' + entry.href);
  check(base, entry.href);
  if (!entry.text.trim()) errors.add('Empty search entry ' + entry.href);
}
if (!index.length) errors.add('No search results in index');
if (errors.size) throw new Error([...errors].join('\n'));
console.log('Verified ' + pages.size + ' pages and ' + index.length + ' search results under ' + base);
