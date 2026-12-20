import { startRazorInterop } from '@sharpite/razor-interop';
import { svelteComponent } from '@sharpite/razor-interop/svelte';
import { mount } from 'svelte';
import { React, startReact } from './interop/react';
import { Vue, startVue } from './interop/vue';
import Counter from './interop/Counter.svelte';
import Owner from './interop/Owner.svelte';
import './styles/app.css';

async function main() {
  await startRazorInterop({ React, Vue, Svelte: svelteComponent(Counter) });
  startReact(document.querySelector('[data-owner="React"]')!);
  startVue(document.querySelector('[data-owner="Vue"]')!);
  mount(Owner, { target: document.querySelector('[data-owner="Svelte"]')! });
}

void main().catch((error: unknown) => {
  document.querySelector('output')!.textContent = String(error);
});
