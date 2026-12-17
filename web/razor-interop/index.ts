import type { Registry } from './interop.ts';
import { RazorRenderer, type Blazor, type RazorInstance } from './renderer.ts';
export type { Registry, WebComponent, WebInstance } from './interop.ts';
export type { RazorInstance } from './renderer.ts';

let renderer: RazorRenderer | undefined;

/** Register JavaScript components, then start the local Razor renderer once per document. */
export async function startRazorInterop(components: Registry = {}): Promise<void> {
  const blazor = (globalThis as typeof globalThis & { Blazor?: Blazor }).Blazor;
  if (!blazor) throw new Error('Blazor is missing. Add the @sharpite/razor-interop/vite plugin.');
  if (renderer) throw new Error('startRazorInterop has already been called for this document.');
  renderer = new RazorRenderer(blazor);
  const url = new URL('/_framework/sharpite.razor-interop.js', document.baseURI).href;
  const module: typeof import('./interop.ts') = await import(/* @vite-ignore */ url);
  module.register(components);
  await blazor.start();
}

/** Mount a C# component exported with RazorOptions.Export inside a dedicated element. */
export function mountRazor<P extends object>(target: HTMLElement, name: string, props: P): RazorInstance<P> {
  if (!renderer) throw new Error('Await startRazorInterop() before mounting Razor components.');
  return renderer.mount(target, name, props);
}
