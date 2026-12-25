import { expect, it, vi } from 'vitest';
import { automationTools, createAutomationHandler } from './automation.ts';

const call = (command: string, args: unknown = {}) => ({ command, argumentsJson: JSON.stringify(args) });

it('imports descriptors without a browser and invokes only explicitly registered callbacks', async () => {
  expect(automationTools.map(tool => tool.name)).toContain('call_bound_method');
  const refresh = vi.fn(async (value: unknown) => ({ value }));
  const handler = createAutomationHandler({ commands: { refresh } });
  await expect(handler(call('call_bound_method', { method: 'refresh', args: [42] }))).resolves.toBe('{"value":42}');
  expect(refresh).toHaveBeenCalledWith(42);
  await expect(handler(call('call_bound_method', { method: 'constructor', args: [] }))).rejects.toThrow('callback');
  await expect(handler(call('call_bound_method', { method: 'refresh', args: [], extra: true }))).rejects.toThrow('argument');
  await expect(handler({ command: 'dom_query', argumentsJson: '{' })).rejects.toThrow('JSON');
  expect(() => createAutomationHandler({ commands: { 'bad name': () => 1 } })).toThrow('callback');
});

it('queries and waits on a document and enforces response and timeout bounds', async () => {
  const node = {
    tagName: 'DIV', id: 'status', textContent: 'Ready', outerHTML: '<div id="status">Ready</div>',
    shadowRoot: null, children: [], getBoundingClientRect: () => ({ x: 1, y: 2, width: 3, height: 4 }),
  };
  const document = {
    defaultView: {}, documentElement: node,
    querySelectorAll: (selector: string) => selector === '#status' ? [node] : [],
  } as unknown as Document;
  const handler = createAutomationHandler({ document, maxWaitMs: 20 });
  expect(JSON.parse(await handler(call('dom_query', { selector: '#status' })))).toMatchObject([{ id: 'status', text: 'Ready' }]);
  expect(JSON.parse(await handler(call('dom_html')))).toBe(node.outerHTML);
  expect(JSON.parse(await handler(call('screenshot_dom')))).toMatchObject({ id: 'status', children: [] });
  expect(JSON.parse(await handler(call('wait_for', { selector: '#status', text: 'Ready', timeoutMs: 0 })))).toMatchObject({ id: 'status' });
  await expect(handler(call('wait_for', { selector: '#missing', timeoutMs: 0 }))).rejects.toThrow('Timed out');
  await expect(handler(call('wait_for', { selector: '#status', timeoutMs: 21 }))).rejects.toThrow('timeoutMs');
});

it('bounds JSON-escaped HTML without splitting a surrogate pair', async () => {
  const node = { outerHTML: '\\"'.repeat(500) };
  const document = { defaultView: {}, documentElement: node } as unknown as Document;
  const handler = createAutomationHandler({ document, maxOutputLength: 256 });
  const escaped = await handler(call('dom_html'));
  expect(escaped.length).toBeLessThanOrEqual(256);
  expect(node.outerHTML.startsWith(JSON.parse(escaped))).toBe(true);

  node.outerHTML = 'a'.repeat(253) + '😀' + 'b'.repeat(300);
  const encoded = await handler(call('dom_html'));
  const html: string = JSON.parse(encoded);
  expect(encoded.length).toBeLessThanOrEqual(256);
  expect(node.outerHTML.startsWith(html)).toBe(true);
  expect(html.charCodeAt(html.length - 1)).not.toBeGreaterThanOrEqual(0xd800);
});

it('caps the configured wait at 25 seconds', () => {
  expect(() => createAutomationHandler({ maxWaitMs: 25000 })).not.toThrow();
  expect(() => createAutomationHandler({ maxWaitMs: 25001 })).toThrow('maxWaitMs');
});

it('updates writable input values and dispatches input and change events', async () => {
  class Element {
    tagName = 'INPUT'; id = 'name'; textContent = ''; outerHTML = '<input id="name">';
    shadowRoot = null; children: never[] = []; disabled = false; readOnly = false; type = 'text';
    events: string[] = []; cancelInput = false; focus() {} dispatchEvent(event: Event) {
      this.events.push(event.type);
      if (event.type === 'beforeinput' && this.cancelInput) event.preventDefault();
      return !event.defaultPrevented;
    }
    getBoundingClientRect() { return { x: 0, y: 0, width: 1, height: 1 }; }
  }
  class Input extends Element { value = 'old'; }
  class Textarea extends Element { value = ''; }
  const input = new Input();
  // Browser native value properties are accessors; emulate one for the fixture.
  Object.defineProperty(Input.prototype, 'value', { set(value: string) { Object.defineProperty(this, 'value', { value, writable: true }); } });
  const document = { defaultView: { HTMLElement: Element, HTMLInputElement: Input, HTMLTextAreaElement: Textarea, Event },
    documentElement: input, querySelectorAll: (selector: string) => selector === '#name' ? [input] : [] } as unknown as Document;
  const handler = createAutomationHandler({ document });
  await handler(call('keyboard_type', { selector: '#name', text: 'new', clear: true }));
  expect(input.value).toBe('new');
  expect(input.events).toEqual(['beforeinput', 'input', 'change']);
  input.cancelInput = true;
  expect(JSON.parse(await handler(call('keyboard_type', { selector: '#name', text: 'blocked', clear: true })))).toMatchObject({ cancelled: true });
  expect(input.value).toBe('new');
  expect(input.events).toEqual(['beforeinput', 'input', 'change', 'beforeinput']);
});

it('allows only registered events and unsubscribes after delivery, timeout and abort', async () => {
  let receive: ((payload: unknown) => void) | undefined;
  const unsubscribe = vi.fn();
  const emit = vi.fn(async (value: unknown) => value);
  const abort = new AbortController();
  const handler = createAutomationHandler({ signal: abort.signal, maxWaitMs: 100, events: {
    update: { emit, subscribe: callback => { receive = callback; return unsubscribe; } },
  } });
  await expect(handler(call('emit_event', { name: 'update', payload: { count: 2 } }))).resolves.toBe('{"count":2}');
  expect(emit).toHaveBeenCalledWith({ count: 2 });
  await expect(handler(call('emit_event', { name: 'constructor' }))).rejects.toThrow('denied');
  const pending = handler(call('wait_for_event', { name: 'update', timeoutMs: 100 }));
  receive!({ count: 3 });
  await expect(pending).resolves.toBe('{"count":3}');
  expect(unsubscribe).toHaveBeenCalledTimes(1);
  await expect(handler(call('wait_for_event', { name: 'update', timeoutMs: 0 }))).rejects.toThrow('Timed out');
  expect(unsubscribe).toHaveBeenCalledTimes(2);
  const cancelled = handler(call('wait_for_event', { name: 'update', timeoutMs: 100 }));
  abort.abort(new Error('session ended'));
  await expect(cancelled).rejects.toThrow('session ended');
  expect(unsubscribe).toHaveBeenCalledTimes(3);
  await expect(handler(call('emit_event', { name: 'update' }))).rejects.toThrow('session ended');
});

it('cleans up a subscription that emits synchronously and rejects disabled event operations', async () => {
  const unsubscribe = vi.fn();
  const handler = createAutomationHandler({ events: { ready: { subscribe: receive => { receive('ready'); return unsubscribe; } } } });
  await expect(handler(call('wait_for_event', { name: 'ready' }))).resolves.toBe('"ready"');
  expect(unsubscribe).toHaveBeenCalledOnce();
  await expect(handler(call('emit_event', { name: 'ready' }))).rejects.toThrow('not enabled');
});

it('dispatches HTML drag events with shared data and honors cancellation', async () => {
  class Transfer { data = 'payload'; }
  class Drag extends Event { dataTransfer: Transfer; constructor(type: string, init: DragEventInit) { super(type, init); this.dataTransfer = init.dataTransfer as unknown as Transfer; } }
  class Mouse extends Event { constructor(type: string, init: MouseEventInit) { super(type, init); } }
  class Element extends EventTarget {
    tagName = 'DIV'; textContent = ''; outerHTML = '<div></div>'; shadowRoot = null; children: never[] = [];
    constructor(public id: string) { super(); }
    getBoundingClientRect() { return { x: 0, y: 0, left: 0, top: 0, width: 1, height: 1 }; }
  }
  const from = new Element('from'), to = new Element('to');
  const document = { defaultView: { MouseEvent: Mouse, DragEvent: Drag, DataTransfer: Transfer }, documentElement: from,
    querySelectorAll: (selector: string) => selector === '#from' ? [from] : selector === '#to' ? [to] : [] } as unknown as Document;
  const seen: string[] = [];
  let transfer: Transfer | undefined;
  from.addEventListener('dragstart', event => { transfer = (event as Drag).dataTransfer; seen.push(event.type); });
  from.addEventListener('dragend', event => { expect((event as Drag).dataTransfer).toBe(transfer); seen.push(event.type); });
  to.addEventListener('dragover', event => { expect((event as Drag).dataTransfer).toBe(transfer); event.preventDefault(); seen.push(event.type); });
  to.addEventListener('drop', event => { expect((event as Drag).dataTransfer).toBe(transfer); seen.push(event.type); });
  const handler = createAutomationHandler({ document });
  expect(JSON.parse(await handler(call('mouse_drag', { selector: '#from', to: '#to' })))).toMatchObject({ started: true, dropped: true });
  expect(seen).toEqual(['dragstart', 'dragover', 'drop', 'dragend']);
  from.addEventListener('dragstart', event => event.preventDefault());
  expect(JSON.parse(await handler(call('mouse_drag', { selector: '#from', to: '#to' })))).toMatchObject({ started: false, dropped: false });
});
