/** One JavaScript component instance controlled by a Razor WebIsland. */
export interface WebInstance<P> {
  update(props: P): void | Promise<void>;
  dispose(): void | Promise<void>;
}

/** Mount a component once, then reconcile each complete set of props. */
export type WebComponent<P, E> =
  (target: HTMLElement, props: P, emit: (event: E) => Promise<void>) => WebInstance<P>;

// Different components have different prop and event types. Erase them only at the interop boundary.
export type Registry = Record<string, WebComponent<never, unknown>>;
const components = new Map<string, WebComponent<unknown, unknown>>();

export function register(entries: Registry) {
  for (const [name, component] of Object.entries(entries)) {
    if (!name.trim() || typeof component !== 'function') throw new TypeError('Invalid WebIsland registration.');
    components.set(name, component as WebComponent<unknown, unknown>);
  }
}

interface EventSink {
  invokeMethodAsync(method: 'DispatchAsync', payload: unknown): Promise<void>;
}

/** Blazor's entry point. The browser may remove a parent before .NET can send dispose. */
export function mount(target: HTMLElement | null, name: string, props: unknown, callback: EventSink): WebInstance<unknown> {
  const component = components.get(name);
  if (!component) throw new Error('Unregistered WebIsland: ' + name);
  // The parent can disappear while the WebView waits for the module import.
  if (!target?.isConnected) return { update() {}, dispose() {} };
  let live = true;
  const instance = component(target, props, async payload => {
    if (live && target.isConnected) await callback.invokeMethodAsync('DispatchAsync', payload);
  });
  const observer = new MutationObserver(() => {
    if (!target.isConnected) void dispose();
  });
  observer.observe(target.ownerDocument, { childList: true, subtree: true });

  let teardown: Promise<void> | undefined;
  function dispose() {
    live = false;
    observer.disconnect();
    teardown ??= Promise.resolve().then(() => instance.dispose());
    return teardown;
  }

  return {
    update(next: unknown) {
      if (live) return instance.update(next);
    },
    dispose
  };
}
