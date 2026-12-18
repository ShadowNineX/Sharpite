import { readFileSync } from 'node:fs';
import { runInNewContext } from 'node:vm';
import { describe, expect, it, vi } from 'vitest';
import { readHostMessage } from './protocol.ts';

const call = { documentId: 'document-1', name: 'greet', id: 1 };

describe('TypeBox host protocol', () => {
  it.each([
    { ...call, kind: 'reply', data: null },
    { ...call, kind: 'reply', error: 'forbidden' },
    { ...call, kind: 'request', data: { query: 'hello' } },
    { ...call, kind: 'event', id: 0, data: [1, 2] },
    { ...call, kind: 'razor', id: 0, name: '', data: 'ipc' },
    { ...call, kind: 'navigate', id: 0, name: '', data: '/settings' },
    { ...call, kind: 'maximize-hover', id: 0, name: 'enter' },
  ])('accepts a valid $kind envelope', message => {
    expect(readHostMessage(JSON.stringify(message))).toEqual(message);
  });

  it.each([
    { ...call, kind: 'reply' },
    { ...call, kind: 'reply', error: 42 },
    { ...call, kind: 'reply', error: 'failed', data: 'ambiguous' },
    { ...call, kind: 'reply', error: 'binding_error' },
    { ...call, kind: 'reply', error: 'binding_error', data: { type: 'MissingFiles', code: 'missing', message: 'Bad' } },
    { ...call, kind: 'reply', error: 'binding_error', data: { type: 'MissingFiles', message: 'Bad' } },
    { ...call, kind: 'reply', error: 'binding_error', data: { type: 'MissingFiles', code: 'bad', message: 'Bad', stack: 'private' } },
    { ...call, kind: 'reply', id: '1', data: true },
    { ...call, kind: 'request', id: 0, data: {} },
    { ...call, kind: 'request', id: 1.5, data: {} },
    { ...call, kind: 'request', id: Number.MAX_SAFE_INTEGER + 1, data: {} },
    { ...call, kind: 'event', id: 0, name: '', data: 1 },
    { ...call, kind: 'event', id: 0, documentId: '', data: 1 },
    { ...call, kind: 'navigate', name: '', id: 0, data: 1 },
    { ...call, kind: 'razor', name: '', id: 0, data: {} },
    { ...call, kind: 'maximize-hover', id: 0, name: 'click' },
    { ...call, kind: 'unexpected', data: true },
  ])('ignores malformed $kind envelopes', message => {
    expect(readHostMessage(JSON.stringify(message))).toBeUndefined();
  });

  it('ignores non-string transport data and malformed JSON', () => {
    for (const input of [null, 1, {}, [], 'null', '[]', '', '{', 'invalid']) {
      expect(readHostMessage(input)).toBeUndefined();
    }
  });
});

// Exercise the exact classic script embedded in the .NET assembly without a DOM dependency.
const bundle = readFileSync(new URL('../dist/runtime/bridge.js', import.meta.url), 'utf8');

function createBridge(razor = false) {
  const postMessage = vi.fn<(text: string) => void>();
  const window = { chrome: { webview: { postMessage } }, get top() { return this; } };
  const reload = vi.fn();
  let pageShow!: (event: { persisted: boolean }) => void;
  const context = {
    window, crypto, setTimeout, clearTimeout, TextEncoder, TextDecoder,
    addEventListener(name: string, handler: typeof pageShow) { if (name === 'pageshow') pageShow = handler; },
    location: { reload },
    SHARPITE_ALLOWED: true, SHARPITE_TRACE: false, SHARPITE_RAZOR: razor, SHARPITE_BORDERLESS: false,
  };
  runInNewContext(bundle, context, { contextCodeGeneration: { strings: false, wasm: false } });
  const bridge = context as typeof context & {
    __sharpite: {
      invoke(name: string, args: unknown[]): Promise<unknown>;
      isBindingError(error: unknown): boolean;
      on(name: string, handler: () => void): () => void;
      once(name: string, handler: (data: unknown) => void): () => void;
      handle(name: string, handler: () => unknown): () => void;
    };
    __sharpiteReceive(text: unknown): void;
  };
  const result = bridge.__sharpite.invoke('greet', ['Ada']);
  const invocation = JSON.parse(postMessage.mock.lastCall![0]);
  const reply = { name: invocation.name, id: invocation.id, documentId: invocation.documentId, kind: 'reply' };
  return { receive: bridge.__sharpiteReceive, client: bridge.__sharpite, reply, result, postMessage, pageShow, reload };
}

it('distinguishes skipped parameters from explicit nulls on the wire', async () => {
  const { client, postMessage, receive, reply, result } = createBridge();
  receive(JSON.stringify({ ...reply, data: 'hello' }));
  await result;
  for (const [args, omitted] of [
    [['id'], undefined],
    [['id', null], undefined],
    [['id', undefined], '01'],
    [['id', undefined, false], '010'],
  ] as const) {
    const pending = client.invoke('launch', [...args]);
    const message = JSON.parse(postMessage.mock.lastCall![0]);
    expect(message.omitted).toBe(omitted);
    expect(message.data).toEqual(JSON.parse(JSON.stringify(args)));
    receive(JSON.stringify({ ...reply, name: 'launch', id: message.id, data: true }));
    await expect(pending).resolves.toBe(true);
  }
});

describe('Chromium transport', () => {
  function load(allowed: boolean, main: boolean) {
    const post = vi.fn<(text: string) => void>();
    const navigation = new EventTarget();
    const window = { __sharpitePost: post, navigation, get top(): object { return main ? this : {}; } };
    const context = {
      window, crypto, setTimeout, clearTimeout, TextEncoder, TextDecoder, addEventListener: vi.fn(),
      SHARPITE_ALLOWED: allowed, SHARPITE_TRACE: false, SHARPITE_RAZOR: false, SHARPITE_BORDERLESS: false
    };
    runInNewContext(bundle, context, { contextCodeGeneration: { strings: false, wasm: false } });
    return { context, post, navigation };
  }

  it.each([[false, true], [true, false]])('skips an ungranted origin or child frame', (allowed, main) => {
    const { context, post } = load(allowed, main);
    expect(post).not.toHaveBeenCalled();
    expect(context).not.toHaveProperty('__sharpiteReceive');
  });

  it('uses the native function and protects the live document from non-network navigations', () => {
    const { post, navigation } = load(true, true);
    expect(JSON.parse(post.mock.calls[0][0]).kind).toBe('hello');
    const navigate = (url: string) => navigation.dispatchEvent(
      Object.assign(new Event('navigate', { cancelable: true }), { destination: { url } }));
    expect(navigate('about:blank')).toBe(false);
    expect(navigate('data:text/plain,blank')).toBe(false);
    expect(navigate('https://sharpite.localhost/?second')).toBe(true);
    expect(navigate('http://127.0.0.1:5182/')).toBe(true);
  });
});

describe('bridge failure recovery', () => {
  it('only treats a matching failure as a declared error', async () => {
    const { client, result, reply, receive, postMessage } = createBridge();
    const data = { type: 'Offline', code: 'offline', message: 'Try again', details: null };
    const failure = { ...reply, error: 'binding_error', data };
    receive(JSON.stringify({ ...failure, documentId: 'earlier' }));
    receive(JSON.stringify({ ...failure, name: 'other' }));
    receive(JSON.stringify({ ...failure, id: reply.id + 1 }));
    receive(JSON.stringify({ ...reply, data }));
    const value = await result;
    expect(value).toEqual(data);
    expect(client.isBindingError(value)).toBe(false);

    const next = client.invoke(reply.name, []);
    const { id } = JSON.parse(postMessage.mock.lastCall![0]);
    receive(JSON.stringify(failure));
    receive(JSON.stringify({ ...failure, id }));
    receive(JSON.stringify({ ...reply, id, data: false }));
    const error = await next.catch(reason => reason);
    expect(client.isBindingError(error)).toBe(true);
    expect(error).toMatchObject({ name: 'Offline', code: 'offline', details: null });
  });

  it('cancels a timed out call once and ignores its late reply', async () => {
    vi.useFakeTimers();
    try {
      const { result, reply, client, receive, postMessage } = createBridge();
      postMessage.mockClear();
      vi.advanceTimersByTime(29_999);
      expect(postMessage).not.toHaveBeenCalled();
      const timedOut = expect(result).rejects.toThrow('timeout');
      vi.advanceTimersByTime(1);
      await timedOut;
      expect(postMessage).toHaveBeenCalledOnce();
      expect(JSON.parse(postMessage.mock.lastCall![0])).toMatchObject({ ...reply, kind: 'cancel', data: null });

      const retry = client.invoke(reply.name, []);
      const { id } = JSON.parse(postMessage.mock.lastCall![0]);
      postMessage.mockClear();
      receive(JSON.stringify({ ...reply, data: 'late' }));
      receive(JSON.stringify({ ...reply, id, data: false }));
      await expect(retry).resolves.toBe(false);
      vi.advanceTimersByTime(60_000);
      expect(postMessage).not.toHaveBeenCalled();
    } finally { vi.useRealTimers(); }
  });
});

describe('bridge capacity and handlers', () => {
  it('releases pending slots after serialization, transport and host failures', async () => {
    vi.useFakeTimers();
    try {
      const { client, result, reply, postMessage, receive } = createBridge();
      postMessage.mockClear();
      const cycle: unknown[] = [];
      cycle.push(cycle);
      await expect(client.invoke('save', cycle)).rejects.toThrow(/circular/i);
      expect(postMessage).not.toHaveBeenCalled();
      postMessage.mockImplementationOnce(() => { throw new Error('disconnected'); });
      await expect(client.invoke('save', [])).rejects.toThrow('disconnected');
      postMessage.mockClear();

      // The first greeting is still pending. Exactly 255 more requests should fit.
      const pending = Array.from({ length: 255 }, () => client.invoke('save', []));
      await expect(client.invoke('overflow', [])).rejects.toThrow('too_many_calls');
      expect(postMessage).toHaveBeenCalledTimes(255);
      receive(JSON.stringify({ ...reply, error: 'call_failed' }));
      await expect(result).rejects.toThrow('call_failed');
      pending.push(client.invoke('save', []));
      expect(postMessage).toHaveBeenCalledTimes(256);
      const calls = postMessage.mock.calls.map(([text]) => JSON.parse(text));
      postMessage.mockClear();
      for (const [index, call] of calls.entries()) {
        receive(JSON.stringify({ ...reply, name: call.name, id: call.id, data: index }));
      }
      expect(await Promise.all(pending)).toEqual(calls.map((_, index) => index));
      vi.advanceTimersByTime(30_000);
      expect(postMessage).not.toHaveBeenCalled();
    } finally { vi.useRealTimers(); }
  });

  it('contains handler failures and accepts a replacement handler', async () => {
    const { client, result, reply, receive, postMessage } = createBridge();
    receive(JSON.stringify({ ...reply, data: null }));
    await result;
    const request = async (id: number, kind: string, data: unknown) => {
      postMessage.mockClear();
      receive(JSON.stringify({ ...reply, kind: 'request', id, data: null }));
      await new Promise(resolve => setImmediate(resolve));
      expect(postMessage).toHaveBeenCalledOnce();
      expect(JSON.parse(postMessage.mock.lastCall![0])).toMatchObject({ ...reply, id, kind, data });
    };
    await request(1, 'failure', 'no_handler');
    const remove = client.handle(reply.name, () => { throw new Error('private information'); });
    expect(() => client.handle(reply.name, () => 'duplicate')).toThrow('duplicate_handler');
    await request(2, 'failure', 'handler_failed');
    remove();
    const stop = client.handle(reply.name, async () => { throw new Error('private information'); });
    await request(3, 'failure', 'handler_failed');
    stop();
    client.handle(reply.name, () => false);
    remove();
    await request(4, 'result', false);
  });
});

describe('bundled webview bridge', () => {
  it('rejects with public details for a declared C# error', async () => {
    const { receive, reply, result, client } = createBridge();
    const data = { type: 'MissingFiles', code: 'missing', message: 'Choose a file.', details: ['one.zip'] };
    receive(JSON.stringify({ ...reply, error: 'binding_error', data }));
    await expect(result).rejects.toMatchObject({ name: data.type, code: data.code, message: data.message, details: data.details });
    expect(client.isBindingError(await result.catch(error => error))).toBe(true);
    expect(client.isBindingError(Object.assign(new Error(data.message), data, { name: data.type }))).toBe(false);
  });

  it('unsubscribes a one-shot handler before a reentrant event and supports early cancellation', async () => {
    const { client, receive, reply, result, postMessage } = createBridge();
    const fire = () => receive(JSON.stringify({ kind: 'event', name: 'pulse', id: 0, documentId: reply.documentId, data: 7 }));
    const cancelled = vi.fn();
    const first = vi.fn(() => fire());
    const off = client.once('pulse', first);
    client.once('pulse', cancelled)();
    fire();
    fire();
    off();
    expect(first).toHaveBeenCalledExactlyOnceWith(7);
    expect(cancelled).not.toHaveBeenCalled();
    const kinds = postMessage.mock.calls.map(([value]) => JSON.parse(value)).filter(m => m.name === 'pulse');
    expect(kinds.map(m => m.kind)).toEqual(['subscribe', 'unsubscribe']);
    receive(JSON.stringify({ ...reply, data: 'ok' }));
    await result;
  });

  it('keeps re-registered callbacks independent of a previous dispatch and unsubscribe', async () => {
    const { client, receive, reply, result } = createBridge();
    const fire = () => receive(JSON.stringify({ kind: 'event', name: 'pulse', id: 0, documentId: reply.documentId, data: 1 }));
    const callback = vi.fn();
    client.once('pulse', () => {
      stop();
      client.on('pulse', callback);
    });
    client.on('pulse', vi.fn());
    const stop = client.on('pulse', callback);
    fire();
    expect(callback).not.toHaveBeenCalled();
    stop();
    fire();
    expect(callback).toHaveBeenCalledExactlyOnceWith(1);
    receive(JSON.stringify({ ...reply, data: 'ok' }));
    await result;
  });

  it('starts newly registered listeners with the following event', async () => {
    const { client, receive, reply, result } = createBridge();
    const fire = () => receive(JSON.stringify({ kind: 'event', name: 'pulse', id: 0, documentId: reply.documentId, data: 1 }));
    const later = vi.fn();
    const off = client.on('pulse', () => client.on('pulse', later));
    fire();
    expect(later).not.toHaveBeenCalled();
    off();
    fire();
    expect(later).toHaveBeenCalledOnce();
    receive(JSON.stringify({ ...reply, data: 'ok' }));
    await result;
  });

  it('reports bounded local errors with a source position and excludes URL parameters', () => {
    const handlers = new Map<string, (event: unknown) => void>();
    const messages: { kind: string; data?: string }[] = [];
    const postMessage = (text: string) => messages.push(JSON.parse(text));
    const window = { chrome: { webview: { postMessage } }, get top() { return this; } };
    runInNewContext(bundle, {
      window, crypto, TextEncoder, TextDecoder, setTimeout, clearTimeout,
      addEventListener: (name: string, handler: (event: unknown) => void) => handlers.set(name, handler),
      SHARPITE_ALLOWED: true, SHARPITE_TRACE: true, SHARPITE_RAZOR: false, SHARPITE_BORDERLESS: false,
    });
    handlers.get('error')!({ filename: 'https://localhost/src/app.ts?query=private', lineno: 8, colno: 4, message: 'oops' });
    handlers.get('unhandledrejection')!({ reason: 'x'.repeat(5000) });
    const errors = messages.filter(message => message.kind === 'clientError');
    expect(errors[0]?.data).toEqual('app.ts(8,4): oops');
    expect(errors[1]?.data).toHaveLength(2048);
  });
  it('only enables custom title bar actions for opted-in windows and trusted input', () => {
    class Element {
      constructor(readonly control = "drag", readonly interactive = false) {}
      getAttribute() { return null; }
      hasAttribute() { return false; }
      matches(selector: string) { return selector.includes("button") && this.interactive; }
    }
    const listeners = new Map<string, (event: unknown) => void>();
    const messages: string[] = [];
    const postMessage = (text: string) => {
      const { kind, name } = JSON.parse(text);
      if (kind === 'window') messages.push(name);
    };
    const start = (borderless: boolean) => {
      const window = { chrome: { webview: { postMessage } }, get top() { return this; } };
      runInNewContext(bundle, {
        window, crypto, Element, TextEncoder, TextDecoder,
        getComputedStyle: (element: Element) => ({ getPropertyValue: () => element.control }),
        addEventListener: (name: string, handler: (event: unknown) => void) => listeners.set(name, handler),
        SHARPITE_ALLOWED: true, SHARPITE_TRACE: false, SHARPITE_RAZOR: false, SHARPITE_BORDERLESS: borderless,
      });
    };
    start(false);
    expect(listeners.has('mousedown')).toBe(false);
    expect(listeners.has('click')).toBe(false);
    start(true);
    const input = { target: new Element(), button: 0, isTrusted: true, preventDefault: vi.fn() };
    const down = listeners.get('mousedown')!;
    const click = listeners.get('click')!;
    down({ ...input, target: new Element("none", true) });
    down({ ...input, target: new Element("drag", true) });
    down({ ...input, target: new Element("no-drag") });
    down({ ...input, target: new Element('minimize') });
    down({ ...input, button: 2 });
    click({ ...input, target: new Element('close'), isTrusted: false });
    click({ ...input, target: new Element('quit') });
    expect(messages).toEqual([]);
    down(input);
    down({ ...input, detail: 2 });
    const actions = ['minimize', 'maximize', 'restore', 'toggle-maximize', 'close'];
    for (const action of actions) click({ ...input, target: new Element(action) });
    expect(messages).toEqual(['drag', 'toggle-maximize', ...actions]);
  });

  it('scales the Snap target, clears it under a modal and restores the current action', () => {
    const listeners = new Map<string, () => void>();
    const regions: unknown[] = [];
    const postMessage = (text: string) => {
      const { name, data } = JSON.parse(text);
      if (name === 'maximize-region') regions.push(data);
    };
    const window = { devicePixelRatio: 2, chrome: { webview: { postMessage } }, get top() { return this; } };
    const button = {
      isConnected: true, control: 'toggle-maximize',
      getAttribute: () => null, hasAttribute: () => false, matches: () => false, closest: () => null,
      setAttribute: vi.fn(), removeAttribute: vi.fn(), querySelectorAll: () => [],
      contains: (element: unknown): boolean => element === button,
      getBoundingClientRect: () => ({ left: 15, top: 5, right: 65, bottom: 45, width: 50, height: 40 }),
    };
    let covered = false;
    runInNewContext(bundle, {
      window, crypto, TextEncoder, TextDecoder,
      document: {
        documentElement: button, createElement: () => ({}),
        elementFromPoint: () => covered ? {} : button,
      },
      getComputedStyle: () => ({ getPropertyValue: () => button.control }),
      addEventListener: (name: string, handler: () => void) => listeners.set(name, handler),
      requestAnimationFrame: (refresh: () => void) => refresh(),
      ResizeObserver: class { observe() {} unobserve() {} },
      MutationObserver: class { observe() {} },
      SHARPITE_ALLOWED: true, SHARPITE_TRACE: false, SHARPITE_RAZOR: false, SHARPITE_BORDERLESS: true,
    });
    listeners.get('DOMContentLoaded')!();
    listeners.get('scroll')!();
    covered = true;
    listeners.get('toggle')!();
    button.control = 'maximize';
    covered = false;
    listeners.get('toggle')!();
    button.isConnected = false;
    listeners.get('resize')!();
    const rectangle = { left: 30, top: 10, right: 130, bottom: 90 };
    expect(regions).toEqual([{ ...rectangle, toggle: true }, undefined, { ...rectangle, toggle: false }, undefined]);
  });

  it('retains the pending call until a valid reply matches the document, name and ID', async () => {
    const { receive, reply, result } = createBridge();
    receive('bad json');
    receive(JSON.stringify({ ...reply, data: 'bad', error: 42 }));
    receive(JSON.stringify({ ...reply, data: 'bad', name: 'other' }));
    receive(JSON.stringify({ ...reply, data: 'bad', documentId: 'old' }));
    receive(JSON.stringify({ ...reply, data: 'bad', id: 2 }));
    receive(JSON.stringify({ ...reply, data: 'Hello, Ada!' }));
    await expect(result).resolves.toBe('Hello, Ada!');
  });

  it('rejects a matching error reply', async () => {
    const { receive, reply, result } = createBridge();
    receive(JSON.stringify({ ...reply, error: 'forbidden' }));
    await expect(result).rejects.toThrow('forbidden');
  });

  it('lets people take longer than the ordinary call timeout in a native dialog', async () => {
    vi.useFakeTimers();
    try {
      const { receive, result, reply, client, postMessage } = createBridge();
      receive(JSON.stringify({ ...reply, data: true }));
      await result;
      const choice = client.invoke('desktop:dialogs.confirm', ['Editor', 'Close?']);
      const invocation = JSON.parse(postMessage.mock.lastCall![0]);
      postMessage.mockClear();
      vi.advanceTimersByTime(60_000);
      expect(postMessage).not.toHaveBeenCalled();
      receive(JSON.stringify({ ...reply, name: invocation.name, id: invocation.id, data: false }));
      await expect(choice).resolves.toBe(false);
    } finally { vi.useRealTimers(); }
  });

  it('reconnects a cached page and restores only active subscriptions', async () => {
    const { client, result, reply, pageShow, receive, postMessage } = createBridge();
    const handler = vi.fn();
    client.on('pulse', handler);
    client.on('removed', handler)();
    postMessage.mockClear();
    pageShow({ persisted: false });
    expect(postMessage).not.toHaveBeenCalled();
    pageShow({ persisted: true });
    await expect(result).rejects.toThrow('document_replaced');
    const messages = postMessage.mock.calls.map(([text]) => JSON.parse(text));
    expect(messages.map(m => [m.kind, m.name])).toEqual([['hello', ''], ['subscribe', 'pulse']]);
    const current = messages[0].documentId;
    expect(current).not.toBe(reply.documentId);
    expect(messages[1].documentId).toBe(current);
    const pulse = { kind: 'event', name: 'pulse', id: 0, data: 'active' };
    receive(JSON.stringify({ ...pulse, documentId: reply.documentId }));
    receive(JSON.stringify({ ...pulse, documentId: current }));
    expect(handler).toHaveBeenCalledExactlyOnceWith('active');
  });

  it('drops asynchronous results belonging to a previous session', async () => {
    const { client, receive, reply, result, pageShow, postMessage } = createBridge();
    let finish!: (value: string) => void;
    const work = new Promise<string>(resolve => { finish = resolve; });
    client.handle('read', () => work);
    receive(JSON.stringify({ ...reply, kind: 'request', name: 'read', data: null }));
    await Promise.resolve();
    pageShow({ persisted: true });
    await expect(result).rejects.toThrow('document_replaced');
    postMessage.mockClear();
    finish('old');
    await new Promise(resolve => setImmediate(resolve));
    expect(postMessage).not.toHaveBeenCalled();
  });

  it('reloads a cached Razor page so the component tree is rebuilt', async () => {
    const { pageShow, reload, receive, reply, result } = createBridge(true);
    receive(JSON.stringify({ ...reply, data: null }));
    await result;
    pageShow({ persisted: true });
    expect(reload).toHaveBeenCalledOnce();
  });
});
