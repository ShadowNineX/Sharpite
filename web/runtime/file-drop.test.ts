import { describe, expect, it, vi } from 'vitest';
import { createFileDropTargets, type FileDropTarget } from './file-drop.js';

function zone(id: string, classes: string[] = []) {
  const attributes = new Set<string>();
  const element = {
    id,
    classList: classes,
    removeAttribute: (name: string) => attributes.delete(name),
    setAttribute: (name: string) => attributes.add(name),
  } as unknown as Element;
  return { element, hovering: () => attributes.has('data-file-drop-hover') };
}

function setup() {
  const first = zone('reports', ['drop-zone', 'highlight']);
  const second = zone('photos');
  const closest = vi.fn<(selector: string) => Element | null>();
  const elementFromPoint = vi.fn<(_: number, __: number) => Pick<Element, 'closest'> | null>(() => ({ closest }));
  const document = { defaultView: { devicePixelRatio: 2 }, elementFromPoint } as unknown as Document;
  let handler: ((value: unknown) => void) | undefined;
  const stop = vi.fn(() => { handler = undefined; });
  const subscribe = vi.fn((receive: (data: unknown) => void) => {
    handler = receive;
    return stop;
  });
  const controller = createFileDropTargets(document, subscribe);
  return { controller, first, second, closest, elementFromPoint, subscribe, stop,
    emit: (value: unknown) => handler?.(value) };
}

describe('file drop zones', () => {
  it('uses CSS viewport coordinates, the nearest opted-in element, and grouped paths', () => {
    const { controller, first, second, closest, elementFromPoint, emit } = setup();
    const received = vi.fn(() => expect(second.hovering()).toBe(false));
    controller.listen(received);

    closest.mockReturnValue(first.element);
    emit({ phase: 'enter', x: 25, y: 30, paths: ['one'] });
    expect(elementFromPoint).toHaveBeenLastCalledWith(12.5, 15);
    expect(closest).toHaveBeenLastCalledWith('[data-file-drop-target]');
    expect(first.hovering()).toBe(true);

    closest.mockReturnValue(second.element);
    emit({ phase: 'over', x: 40, y: 60 });
    expect(first.hovering()).toBe(false);
    expect(second.hovering()).toBe(true);
    expect(received).not.toHaveBeenCalled();

    emit({ phase: 'drop', x: 40, y: 60, paths: ['one', 'two'] });
    expect(received).toHaveBeenCalledExactlyOnceWith({
      x: 20, y: 30, paths: ['one', 'two'], target: { id: 'photos', classes: [] },
    });
  });

  it('clears hover on leave, outside an opted-in target, and on page cleanup', () => {
    const { controller, first, closest, emit } = setup();
    const received = vi.fn();
    controller.listen(received);
    closest.mockReturnValue(first.element);
    const over = { phase: 'over', x: 4, y: 4 };
    emit(over);
    emit({ phase: 'leave' });
    expect(first.hovering()).toBe(false);
    emit(over);
    controller.clear();
    expect(first.hovering()).toBe(false);
    emit(over);
    closest.mockReturnValue(null);
    emit(over);
    expect(first.hovering()).toBe(false);
    emit({ ...over, phase: 'drop', paths: ['one'] });
    expect(received).not.toHaveBeenCalled();
  });

  it('shares hover across subscribers and releases it on the final unsubscribe', () => {
    const { controller, first, closest, emit, subscribe, stop } = setup();
    const primary = vi.fn<(event: FileDropTarget) => void>();
    const secondary = vi.fn();
    const removePrimary = controller.listen(primary);
    const removeSecondary = controller.listen(secondary);
    expect(subscribe).toHaveBeenCalledTimes(1);
    closest.mockReturnValue(first.element);
    emit({ phase: 'over', x: 4, y: 4 });
    removeSecondary();
    removeSecondary();
    expect(first.hovering()).toBe(true);
    expect(stop).not.toHaveBeenCalled();
    const paths = ['one'];
    emit({ phase: 'drop', x: 4, y: 4, paths });
    paths.push('two');
    expect(primary).toHaveBeenCalledExactlyOnceWith({
      x: 2, y: 2, paths: ['one'], target: { id: 'reports', classes: ['drop-zone', 'highlight'] },
    });
    expect(secondary).not.toHaveBeenCalled();
    emit({ phase: 'over', x: 4, y: 4 });
    removePrimary();
    expect(first.hovering()).toBe(false);
    expect(stop).toHaveBeenCalledTimes(1);
  });

  it('rejects malformed or empty drops and clears hover before a valid callback throws', () => {
    const { controller, first, closest, emit } = setup();
    const error = vi.spyOn(console, 'error').mockImplementation(() => {});
    try {
      const callback = vi.fn(() => { throw new Error('test error'); });
      const second = vi.fn();
      controller.listen(callback);
      controller.listen(second);
      closest.mockReturnValue(first.element);
      const over = { phase: 'over', x: 4, y: 4 };
      for (const paths of [[], [3]]) {
        emit(over);
        emit({ ...over, phase: 'drop', paths });
        expect(first.hovering()).toBe(false);
      }
      expect(second).not.toHaveBeenCalled();
      emit(over);
      emit({ ...over, phase: 'drop', paths: ['one'] });
      expect(first.hovering()).toBe(false);
      expect(callback).toHaveBeenCalledTimes(1);
      expect(second).toHaveBeenCalledTimes(1);
      expect(error).toHaveBeenCalledTimes(1);
    } finally { error.mockRestore(); }
  });
});
