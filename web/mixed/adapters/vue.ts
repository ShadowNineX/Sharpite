import { createApp, shallowRef, type ObjectDirective, type VNode } from 'vue';
import type { WebComponent } from '../dist/index.js';
import { attachRazor, type AttachedRazor } from '../dist/adapter.js';

/** Wrap a Vue render function for a Razor WebIsland. */
export function vueComponent<P, E>(render: (props: P, emit: (event: E) => Promise<void>) => VNode): WebComponent<P, E> {
  return (target, props, emit) => {
    const state = shallowRef<P>(props);
    const app = createApp({ render: () => render(state.value, emit) });
    app.mount(target);
    return { update(next) { state.value = next; }, dispose: () => app.unmount() };
  };
}

/** Bind an exported Razor component to an empty element with a Vue directive. */
export function razorDirective<P extends object>(name: string): ObjectDirective<HTMLElement, P> {
  const instances = new WeakMap<HTMLElement, AttachedRazor<P>>();
  return {
    mounted(target, { value }) { instances.set(target, attachRazor(target, name, value)); },
    updated(target, { value }) { instances.get(target)?.update(value); },
    beforeUnmount(target) {
      instances.get(target)?.dispose();
      instances.delete(target);
    }
  };
}
