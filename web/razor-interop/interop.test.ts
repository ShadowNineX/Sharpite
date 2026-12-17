import { afterEach, expect, test, vi } from 'vitest';
import { mount, register } from './interop.ts';

afterEach(() => { vi.unstubAllGlobals(); });

test('only registered components may be mounted by name', () => {
  const target = {} as HTMLElement;
  expect(() => mount(target, 'constructor', {}, { invokeMethodAsync: vi.fn() })).toThrow('Unregistered');
});

test('a late mount after Razor removed the element creates no detached application', async () => {
  const component = vi.fn();
  register({ late: component });
  const instance = mount(null, 'late', {}, { invokeMethodAsync: vi.fn() });
  await instance.update({});
  await instance.dispose();
  expect(component).not.toHaveBeenCalled();
});

test('web islands stop forwarding detached events and dispose exactly once', async () => {
  const target = { isConnected: true, ownerDocument: {} };
  let detached!: () => void;
  let emit!: (value: unknown) => Promise<void>;
  const disconnect = vi.fn();
  vi.stubGlobal('MutationObserver', class {
    constructor(callback: () => void) { detached = callback; }
    observe() {}
    disconnect = disconnect;
  });
  const dispose = vi.fn();
  const update = vi.fn();
  const invokeMethodAsync = vi.fn(async () => {});
  register({ test: (_target, _props, send) => { emit = send; return { update, dispose }; } });
  const instance = mount(target as HTMLElement, 'test', {}, { invokeMethodAsync });
  await emit(1);
  instance.update(2);
  target.isConnected = false;
  await emit(3);
  detached();
  await instance.dispose();
  instance.update(4);
  expect(invokeMethodAsync.mock.calls).toEqual([['DispatchAsync', 1]]);
  expect(update.mock.calls).toEqual([[2]]);
  expect(dispose).toHaveBeenCalledOnce();
  expect(disconnect).toHaveBeenCalled();
});
