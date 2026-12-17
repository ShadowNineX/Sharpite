import { mount, unmount, type Component } from 'svelte';
import { writable, type Readable } from 'svelte/store';
import type { WebComponent } from '../dist/index.js';
import { attachRazor } from '../dist/adapter.js';

/** The props accepted by a Svelte component hosted in a Razor WebIsland. */
export interface IslandProps<P, E> {
  state: Readable<P>;
  emit: (event: E) => Promise<void>;
}

/** Mount a Svelte component and publish new props through its state store. */
export function svelteComponent<P, E>(component: Component<IslandProps<P, E>>): WebComponent<P, E> {
  return (target, props, emit) => {
    const state = writable(props);
    const instance = mount(component, { target, props: { state, emit } });
    return { update: state.set, dispose: () => unmount(instance) };
  };
}

/** Create a Svelte action for an exported Razor component. */
export function razorAction<P extends object>(name: string) {
  return (target: HTMLElement, props: P) => {
    const instance = attachRazor(target, name, props);
    return { update: instance.update, destroy: instance.dispose };
  };
}
