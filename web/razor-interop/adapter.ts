import { mountRazor } from './index.ts';

/** Framework lifecycle hooks are synchronous. Surface asynchronous failures as page errors. */
export interface AttachedRazor<P> {
  update(props: P): void;
  dispose(): void;
}

function report(error: unknown) {
  if (typeof globalThis.reportError === 'function') globalThis.reportError(error);
  else console.error('Sharpite Razor component failed', error);
}

export function attachRazor<P extends object>(target: HTMLElement, name: string, props: P): AttachedRazor<P> {
  const instance = mountRazor(target, name, props);
  void instance.ready.catch(report);
  return {
    update(next) { void instance.update(next).catch(report); },
    dispose() { void instance.dispose().catch(report); }
  };
}
