async function until(condition: () => boolean, step: string, observed?: () => string) {
  if (condition()) return;
  await new Promise<void>((resolve, reject) => {
    const observer = new MutationObserver(() => {
      if (!condition()) return;
      observer.disconnect();
      clearTimeout(timer);
      resolve();
    });
    const timer = setTimeout(() => {
      observer.disconnect();
      reject(new Error('Timed out waiting for ' + step + (observed ? ' (' + observed() + ')' : '')));
    }, 10_000);
    observer.observe(document.body, {
      childList: true, subtree: true, characterData: true, attributeFilter: ['data-events']
    });
  });
}

async function check(owner: string, guest: string) {
  const label = guest + ' in ' + owner;
  const selector = '[data-owner="' + owner + '"][data-guest="' + guest + '"]';
  const button = () => document.querySelector<HTMLButtonElement>(selector + ' .step');
  const toggle = () => document.querySelector<HTMLButtonElement>(selector + ' .toggle')!.click();
  const display = () => button()?.querySelector('span')?.textContent;
  const events = () => document.querySelector<HTMLElement>(selector + ' .surface')?.dataset.events;
  const expect = (value: number, step: string) => until(() =>
    display() === String(value) && events() === String(value),
    label + ' to display ' + value + ' and receive exactly ' + value + ' events after ' + step,
    () => 'display=' + display() + ', events=' + events() +
      ', toggle=' + document.querySelector(selector + ' .toggle')?.textContent?.trim() +
      ', roots=' + document.querySelector(selector + ' .surface')?.childElementCount);
  await expect(0, 'mount');
  const initial = button()!;
  initial.click();
  await expect(1, 'first click');
  if (button() !== initial) throw new Error(label + ' replaced its DOM on a prop update.');
  toggle();
  await until(() => !button() && !initial.isConnected, label + ' to unmount');
  initial.click();
  toggle();
  await expect(1, 'remount');
  if (button() === initial) throw new Error(label + ' reused a detached root.');
  button()!.click();
  await expect(2, 'second click');
}

export async function checkAll() {
  for (const name of ['React', 'Vue', 'Svelte']) {
    await check('Razor', name);
    await check(name, 'Razor');
  }
}
