export type FileDropTarget = {
  readonly x: number;
  readonly y: number;
  readonly paths: readonly string[];
  readonly target: { readonly id: string; readonly classes: readonly string[] };
};

const targetSelector = '[data-file-drop-target]';
const hoverAttribute = 'data-file-drop-hover';
type Listener = (drop: FileDropTarget) => void;

export function createFileDropTargets(document: Document, subscribe: (receive: (data: unknown) => void) => () => void) {
  const listeners = new Set<{ notify: Listener }>();
  let unsubscribe: (() => void) | undefined;
  let hovered: Element | null = null;

  function setHover(next: Element | null) {
    if (next === hovered) return;
    hovered?.removeAttribute(hoverAttribute);
    hovered = next;
    hovered?.setAttribute(hoverAttribute, '');
  }

  function receive(data: unknown) {
    if (typeof data !== 'object' || data === null) return;
    const change = data as { phase?: unknown; x?: unknown; y?: unknown; paths?: unknown };
    const { phase, x, y, paths } = change;
    if (phase === 'leave') return setHover(null);
    if (phase !== 'enter' && phase !== 'over' && phase !== 'drop') return;
    if (typeof x !== 'number' || typeof y !== 'number' || !Number.isFinite(x) || !Number.isFinite(y))
      return setHover(null);
    const scale = document.defaultView?.devicePixelRatio || 1;
    const cssX = x / scale;
    const cssY = y / scale;
    const target = document.elementFromPoint(cssX, cssY)?.closest(targetSelector) ?? null;
    if (phase !== 'drop') return setHover(target);
    setHover(null);
    if (!target || !Array.isArray(paths) || !paths.length || !paths.every(path => typeof path === 'string')) return;

    const drop: FileDropTarget = Object.freeze({
      x: cssX,
      y: cssY,
      paths: Object.freeze([...paths] as string[]),
      target: Object.freeze({ id: target.id, classes: Object.freeze(Array.from(target.classList)) }),
    });
    for (const listener of [...listeners]) {
      if (!listeners.has(listener)) continue;
      try { listener.notify(drop); } catch (error) { console.error(error); }
    }
  }

  return {
    listen(notify: Listener) {
      const listener = { notify };
      unsubscribe ??= subscribe(receive);
      listeners.add(listener);
      return () => {
        if (!listeners.delete(listener) || listeners.size) return;
        const stop = unsubscribe;
        unsubscribe = undefined;
        setHover(null);
        stop?.();
      };
    },
    clear() { setHover(null); },
  };
}
