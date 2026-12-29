export type FileDropTarget = {
  readonly x: number;
  readonly y: number;
  readonly paths: readonly string[];
  readonly target: { readonly id: string; readonly classes: readonly string[] };
};

const targetSelector = '[data-file-drop-target]';
const hoverAttribute = 'data-file-drop-hover';
type Listener = (drop: FileDropTarget) => void;

const maxBrowserDropFiles = 64;

export function installBrowserFileDrops(window: Window, send: (files: File[]) => void) {
  let localDrag: DragEvent | undefined;
  const externalFileTransfer = (event: DragEvent) => {
    const { dataTransfer } = event;
    if (!event.isTrusted || (localDrag && !localDrag.defaultPrevented) ||
        !dataTransfer?.types.includes('Files') ||
        event.composedPath().some(target => target instanceof HTMLInputElement && target.type === 'file')) return;
    return dataTransfer;
  };

  window.addEventListener('dragstart', event => {
    if (event.isTrusted) localDrag = event;
  }, true);
  window.addEventListener('dragend', event => {
    if (event.isTrusted) localDrag = undefined;
  }, true);
  window.addEventListener('pagehide', () => { localDrag = undefined; });
  window.addEventListener('dragover', event => {
    if (externalFileTransfer(event)) event.preventDefault();
  }, true);
  window.addEventListener('drop', event => {
    const transfer = externalFileTransfer(event);
    if (event.isTrusted) localDrag = undefined;
    if (!transfer) return;
    event.preventDefault();

    // The drag data store exposes the real file objects only during drop.
    const files = transfer.files;
    if (!files.length || files.length > maxBrowserDropFiles) return;
    const payload: File[] = [];
    for (let index = 0; index < files.length; index++) {
      const file = files.item(index);
      if (!(file instanceof File)) return;
      payload.push(file);
    }
    try { send(payload); } catch { /* Older WebView2 runtimes can reject additional objects. */ }
  }, true);
}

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
    if (phase === 'leave') {
      setHover(null);
      return;
    }
    if (phase !== 'enter' && phase !== 'over' && phase !== 'drop') return;
    if (typeof x !== 'number' || typeof y !== 'number' || !Number.isFinite(x) || !Number.isFinite(y)) {
      setHover(null);
      return;
    }
    const scale = document.defaultView?.devicePixelRatio || 1;
    const cssX = x / scale;
    const cssY = y / scale;
    const target = document.elementFromPoint(cssX, cssY)?.closest(targetSelector) ?? null;
    if (phase !== 'drop') {
      setHover(target);
      return;
    }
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
