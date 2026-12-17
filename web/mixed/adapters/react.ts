import { createElement, useLayoutEffect, useRef, type ReactNode } from 'react';
import { createRoot } from 'react-dom/client';
import type { WebComponent } from '../dist/index.js';
import { attachRazor, type AttachedRazor } from '../dist/adapter.js';

/** Wrap a React render function for a Razor WebIsland, preserving component state on updates. */
export function reactComponent<P, E>(render: (props: P, emit: (event: E) => Promise<void>) => ReactNode): WebComponent<P, E> {
  return (target, props, emit) => {
    const root = createRoot(target);
    const update = (next: P) => root.render(render(next, emit));
    update(props);
    return { update, dispose: () => root.unmount() };
  };
}

/** Create a typed React component for a Razor export. Call once at module scope. */
export function razorComponent<P extends object>(name: string) {
  return function RazorComponent(props: P) {
    const target = useRef<HTMLDivElement>(null);
    const instance = useRef<AttachedRazor<P> | null>(null);
    useLayoutEffect(() => {
      if (instance.current) instance.current.update(props);
      else instance.current = attachRazor(target.current!, name, props);
    }, [props]);
    useLayoutEffect(() => () => {
      instance.current?.dispose();
      instance.current = null;
    }, []);
    return createElement('div', { ref: target });
  };
}
