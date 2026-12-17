const menu = document.querySelector<HTMLButtonElement>('#menu')!;
const navigation = document.querySelector<HTMLElement>('#navigation')!;
const mobile = matchMedia('(max-width: 52rem)');
function showMenu(open: boolean) {
  navigation.dataset.open = String(open);
  menu.setAttribute('aria-expanded', String(open));
  document.querySelector('main')!.inert = open;
}
showMenu(false);
menu.onclick = () => showMenu(navigation.dataset.open !== 'true');
mobile.addEventListener('change', () => showMenu(false));
navigation.addEventListener('click', event => {
  if ((event.target as Element).closest('a')) showMenu(false);
});

const root = document.documentElement;
const theme = document.querySelector<HTMLButtonElement>('#theme')!;
const dark = matchMedia('(prefers-color-scheme: dark)');
function syncTheme() {
  const active = root.dataset.theme ? root.dataset.theme === 'dark' : dark.matches;
  theme.setAttribute('aria-pressed', String(active));
}
syncTheme();
dark.addEventListener('change', syncTheme);
theme.onclick = () => {
  const mode = theme.getAttribute('aria-pressed') === 'true' ? 'light' : 'dark';
  root.dataset.theme = mode;
  try { localStorage.setItem('sharpite-theme', mode); } catch {}
  syncTheme();
};

const copy = document.querySelector<HTMLTemplateElement>('#copy')!;
const languages: Record<string, string> = {
  csharp: 'C#', ts: 'TypeScript', tsx: 'TSX', js: 'JavaScript', html: 'HTML',
  css: 'CSS', sh: 'Shell', powershell: 'PowerShell', xml: 'XML', json: 'JSON', razor: 'Razor'
};
for (const pre of document.querySelectorAll('article pre')) {
  const block = document.createElement('div');
  block.className = 'code';
  const bar = document.createElement('div');
  bar.className = 'code-bar';
  const lang = pre.getAttribute('data-language') ?? 'text';
  bar.textContent = languages[lang] ?? lang;
  const button = copy.content.firstElementChild!.cloneNode(true) as HTMLButtonElement;
  const result = button.querySelector('span')!;
  let timer: number;
  button.onclick = async () => {
    try {
      await navigator.clipboard.writeText(pre.textContent ?? '');
      result.textContent = 'Copied';
      button.classList.add('copied');
    } catch {
      const range = document.createRange();
      range.selectNodeContents(pre);
      const selection = getSelection();
      selection?.removeAllRanges();
      selection?.addRange(range);
      result.textContent = 'Selected for manual copy';
    }
    clearTimeout(timer);
    timer = window.setTimeout(() => {
      button.classList.remove('copied');
      result.textContent = 'Copy';
    }, 2500);
  };
  bar.append(button);
  pre.replaceWith(block);
  block.append(bar, pre);
}

const outline = document.querySelectorAll<HTMLAnchorElement>('.outline a');
if (outline.length) {
  const headings = [...document.querySelectorAll<HTMLElement>('article h2')];
  let selected: HTMLAnchorElement | undefined;
  function highlight() {
    const current = headings.findLastIndex(h => h.getBoundingClientRect().top <= 130);
    const link = outline[current];
    if (link === selected) return;
    selected?.removeAttribute('aria-current');
    link?.setAttribute('aria-current', 'location');
    selected = link;
  }
  highlight();
  window.addEventListener('scroll', highlight, { passive: true });
}

type Entry = { href: string; title: string; label: string; text: string };
const search = document.querySelector<HTMLButtonElement>('#search')!;
const dialog = document.querySelector('dialog')!;
const input = dialog.querySelector('input')!;
const results = dialog.querySelector('ul')!;
const status = dialog.querySelector('p')!;
let entries: Entry[] = [];
function filter() {
  const words = input.value.toLowerCase().trim().split(/\s+/).filter(Boolean);
  results.replaceChildren();
  if (!words.length) {
    status.textContent = 'Search for a feature, a command or an API.';
    return;
  }
  const matches = entries.flatMap(entry => {
    const label = entry.label.toLowerCase();
    const text = entry.text.toLowerCase();
    if (!words.every(word => text.includes(word) || label.includes(word))) return [];
    return [{ entry, score: words.filter(word => label.includes(word)).length }];
  }).sort((a, b) => b.score - a.score).slice(0, 10);
  for (const { entry } of matches) {
    const item = document.createElement('li');
    const link = document.createElement('a');
    link.href = entry.href;
    link.textContent = entry.label;
    const hint = document.createElement('small');
    const preview = entry.text.slice(entry.label.length).trim();
    hint.textContent = entry.title !== entry.label ? entry.title :
      preview.length <= 90 ? preview : preview.slice(0, 90).replace(/\s+\S*$/, '') + '…';
    link.append(hint);
    item.append(link);
    results.append(item);
  }
  const count = matches.length;
  status.textContent = count ? count + (count === 1 ? ' result' : ' results') : 'No matches. Try a shorter search.';
}

async function openSearch() {
  showMenu(false);
  dialog.showModal();
  input.focus();
  input.select();
  if (!entries.length) {
    status.textContent = 'Loading search…';
    try {
      const response = await fetch(dialog.dataset.index!);
      if (!response.ok) throw new Error('Search index unavailable');
      entries = await response.json();
    } catch {
      status.textContent = 'Search could not load. Close and reopen to retry.';
      return;
    }
  }
  filter();
}
search.onclick = openSearch;
dialog.querySelector('button')!.onclick = () => dialog.close();
results.onclick = () => dialog.close();
input.oninput = () => { if (entries.length) filter(); };
document.addEventListener('keydown', event => {
  if (event.key.toLowerCase() === 'k' && (event.ctrlKey || event.metaKey)) {
    event.preventDefault();
    void openSearch();
  } else if (dialog.open) {
    const links = [...results.querySelectorAll('a')];
    const current = links.findIndex(a => a === document.activeElement);
    if (event.key === 'Enter' && document.activeElement === input) links[0]?.click();
    if (event.key === 'ArrowDown' || event.key === 'ArrowUp') {
      event.preventDefault();
      (links[current + (event.key === 'ArrowDown' ? 1 : -1)] ?? input).focus();
    }
  } else if (event.key === 'Escape' && navigation.dataset.open === 'true') {
    showMenu(false);
    menu.focus();
  }
});

export {};
