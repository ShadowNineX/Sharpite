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

it('updates writable input values and dispatches input and change events', async () => {
  class Element {
    tagName = 'INPUT'; id = 'name'; textContent = ''; outerHTML = '<input id="name">';
    shadowRoot = null; children: never[] = []; disabled = false; readOnly = false; type = 'text';
    events: string[] = []; focus() {} dispatchEvent(event: Event) { this.events.push(event.type); return true; }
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
  expect(input.events).toEqual(['input', 'change']);
});
