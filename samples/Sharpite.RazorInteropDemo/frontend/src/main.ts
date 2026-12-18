import { startRazorInterop } from '@sharpite/razor-interop';
import { svelteComponent } from '@sharpite/razor-interop/svelte';
import { isSmokeTest, completeSmoke } from '@sharpite/bindings';
import { mount } from 'svelte';
import { React, startReact } from './react';
import { Vue, startVue } from './vue';
import Counter from './Counter.svelte';
import Owner from './Owner.svelte';
import { checkAll } from './smoke';

async function main() {
  const smoke = await isSmokeTest();
  const fail = (error: unknown) => {
    document.querySelector('output')!.textContent = String(error);
    if (smoke) void completeSmoke('Failed: ' + String(error));
  };
  window.addEventListener('unhandledrejection', event => fail(event.reason));
  window.addEventListener('error', event => fail(event.message));
  try {
    await startRazorInterop({ React, Vue, Svelte: svelteComponent(Counter) });
    startReact(document.querySelector('[data-owner="React"]')!);
    startVue(document.querySelector('[data-owner="Vue"]')!);
    mount(Owner, { target: document.querySelector('[data-owner="Svelte"]')! });
    if (smoke) {
      if (import.meta.env.DEV && location.search === '?check-navigation') {
        const { checkNavigation } = await import('./navigation');
        await checkNavigation(checkAll);
        await completeSmoke('ok:navigation');
      } else {
        await checkAll();
        await completeSmoke('ok');
      }
    }
  } catch (error) { fail(error); }
}

void main();
