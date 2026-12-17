interface Root {
  setParameters(props: object): Promise<void>;
  dispose(): Promise<void>;
}

export interface Blazor {
  start(): Promise<void>;
  rootComponents: { add(element: HTMLElement, name: string, props: object): Promise<Root> };
  sharpiteReady?: (name: string) => void;
}

/** A Razor component owned by a JavaScript framework. Operations execute in call order. */
export interface RazorInstance<P> {
  readonly ready: Promise<void>;
  update(props: P): Promise<void>;
  dispose(): Promise<void>;
}

export class RazorRenderer {
  private readonly names = new Set<string>();
  private readonly attached: Promise<void>;

  constructor(private readonly blazor: Blazor) {
    // Blazor.start resolves before the WebView attaches the renderer. The initializer
    // receives the exported names synchronously once dynamic roots can be created.
    this.attached = new Promise(resolve => {
      blazor.sharpiteReady = name => {
        this.names.add(name);
        resolve();
      };
    });
  }

  mount<P extends object>(target: HTMLElement, name: string, props: P): RazorInstance<P> {
    const holder = target.ownerDocument.createElement('div');
    target.appendChild(holder);
    let disposed = false;
    let cancel!: () => void;
    const cancelled = new Promise<void>(resolve => { cancel = resolve; });
    let root: Root | undefined;
    let cleanup: Promise<void> | undefined;
    const parameters = (next: P) => Object.fromEntries(Object.entries(next).map(([key, value]) => [
      key, typeof value === 'function'
        ? (...args: unknown[]) => { if (!disposed) return value(...args); }
        : value
    ]));

    const ready = (async () => {
      let timer: ReturnType<typeof setTimeout> | undefined;
      try {
        await Promise.race([
          this.attached, cancelled,
          new Promise<never>((_, reject) => {
            timer = setTimeout(() => reject(new Error('Razor renderer unavailable. Check UseRazor and Export.')), 10000);
          })
        ]);
        if (disposed) return;
        if (!this.names.has(name)) throw new Error('Razor component was not exported: ' + name);
        root = await this.blazor.rootComponents.add(holder, name, parameters(props));
      } catch (error) {
        holder.remove();
        throw error;
      } finally {
        clearTimeout(timer);
      }
    })();
    let pending = ready;
    return {
      ready,
      update(next) {
        if (disposed) return Promise.reject(new Error('This Razor component is disposed.'));
        const operation = pending.then(async () => {
          await ready;
          if (!disposed) await root?.setParameters(parameters(next));
        });
        // An update can fail transiently. Keep its rejection visible to the caller
        // while allowing the next update to proceed if the initial mount succeeded.
        pending = operation.catch(() => {});
        return operation;
      },
      dispose() {
        disposed = true;
        cancel();
        cleanup ??= pending.catch(() => {}).then(async () => {
          try { await root?.dispose(); } finally { holder.remove(); }
        });
        return cleanup;
      }
    };
  }
}
