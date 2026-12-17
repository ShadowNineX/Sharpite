import { expect, test, vi } from 'vitest';
import { RazorRenderer, type Blazor } from './renderer.ts';

function setup() {
  const remove = vi.fn();
  const element = {
    ownerDocument: { createElement: () => ({ remove }) },
    appendChild: vi.fn()
  } as unknown as HTMLElement;
  const root = { setParameters: vi.fn(async (_props: object) => {}), dispose: vi.fn(async () => {}) };
  const add = vi.fn(async (_element: HTMLElement, _name: string, _props: object) => root);
  const blazor: Blazor = { start: async () => {}, rootComponents: { add } };
  const renderer = new RazorRenderer(blazor);
  return { renderer, element, remove, root, add, ready: () => blazor.sharpiteReady!('counter') };
}

test('removing a root before the renderer attaches cancels its pending mount', async () => {
  const { renderer, element, remove, add, ready } = setup();
  const instance = renderer.mount(element, 'counter', {});
  await instance.dispose();
  ready();
  await instance.ready;
  expect(add).not.toHaveBeenCalled();
  expect(remove).toHaveBeenCalledOnce();
});

test('rejects unknown exports before invoking .NET', async () => {
  const { renderer, element, remove, add, ready } = setup();
  ready();
  const instance = renderer.mount(element, 'unregistered', {});
  await expect(instance.ready).rejects.toThrow('not exported');
  expect(add).not.toHaveBeenCalled();
  expect(remove).toHaveBeenCalledOnce();
});

test('mounts once, serializes updates and suppresses callbacks after disposal', async () => {
  const { renderer, element, root, remove, add, ready } = setup();
  const selected = vi.fn();
  const instance = renderer.mount(element, 'counter', { value: 1, selected });
  const first = instance.update({ value: 2, selected });
  const second = instance.update({ value: 3, selected });
  expect(add).not.toHaveBeenCalled();
  ready();
  await Promise.all([first, second]);
  expect(add).toHaveBeenCalledOnce();
  expect(root.setParameters.mock.calls.map(([props]) => (props as { value: number }).value)).toEqual([2, 3]);
  const callback = (add.mock.calls[0][2] as { selected: (n: number) => void }).selected;
  callback(4);
  await Promise.all([instance.dispose(), instance.dispose()]);
  callback(5);
  expect(selected.mock.calls).toEqual([[4]]);
  expect(root.dispose).toHaveBeenCalledOnce();
  expect(remove).toHaveBeenCalledOnce();
  await expect(instance.update({ value: 6, selected })).rejects.toThrow('disposed');
});

test('waits for a mounting root to finish before tearing it down', async () => {
  const { renderer, element, root, add, ready } = setup();
  let resolve!: (value: typeof root) => void;
  add.mockImplementationOnce(() => new Promise(resolveRoot => { resolve = resolveRoot; }));
  ready();
  const instance = renderer.mount(element, 'counter', {});
  await vi.waitFor(() => expect(add).toHaveBeenCalledOnce());
  const cleanup = instance.dispose();
  expect(root.dispose).not.toHaveBeenCalled();
  resolve(root);
  await cleanup;
  expect(root.dispose).toHaveBeenCalledOnce();
});

test('one failed parameter update does not poison later updates', async () => {
  const { renderer, element, root, ready } = setup();
  ready();
  const instance = renderer.mount(element, 'counter', { value: 0 });
  await instance.ready;
  root.setParameters.mockRejectedValueOnce(new Error('Invalid parameter'));
  await expect(instance.update({ value: -1 })).rejects.toThrow('Invalid parameter');
  await instance.update({ value: 2 });
  expect(root.setParameters).toHaveBeenLastCalledWith({ value: 2 });
  await instance.dispose();
});
