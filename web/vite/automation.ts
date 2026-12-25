/** Optional document and limits for an explicitly installed automation handler. */
export interface AutomationOptions {
  document?: Document;
  maxResults?: number;
  maxOutputLength?: number;
  maxWaitMs?: number;
  /** Explicitly exposed application callbacks; no bridge methods are discovered automatically. */
  commands?: Readonly<Record<string, (...args: unknown[]) => unknown | Promise<unknown>>>;
}

interface AutomationRequest { command: string; argumentsJson: string }
type Args = Record<string, unknown>;
type Property = { type: 'string' | 'number' | 'boolean' | 'array'; description: string; items?: object };
const selector: Property = { type: 'string', description: 'CSS selector. Open shadow roots are searched as well.' };
const text: Property = { type: 'string', description: 'Text to enter or find.' };
const number = (description: string): Property => ({ type: 'number', description });
const boolean = (description: string): Property => ({ type: 'boolean', description });
const tool = (name: string, description: string, properties: Record<string, Property>, required: string[] = []) =>
  ({ name, description, inputSchema: { type: 'object' as const, properties, required, additionalProperties: false } });

/** Descriptors for exposing the opt-in DOM commands to an MCP client. */
export const automationTools = [
  tool('dom_html', 'Return bounded HTML for the document or a selected element.', { selector }),
  tool('dom_query', 'Describe elements matching a CSS selector.', { selector }, ['selector']),
  tool('screenshot_dom', 'Return a structural DOM snapshot, not an image.', { selector }),
  tool('mouse_move', 'Dispatch synthetic mouse movement to an element.', { selector }, ['selector']),
  tool('mouse_click', 'Click an element using synthetic DOM events.', { selector }, ['selector']),
  tool('mouse_drag', 'Dispatch synthetic drag events between two elements.', { selector, to: { type: 'string', description: 'Destination CSS selector.' } }, ['selector', 'to']),
  tool('mouse_scroll', 'Scroll an element or the document.', { selector, x: number('Horizontal scroll delta.'), y: number('Vertical scroll delta.') }),
  tool('keyboard_type', 'Type into an input, textarea or editable element.', { selector, text, clear: boolean('Replace existing text first.') }, ['selector', 'text']),
  tool('keyboard_press', 'Dispatch a synthetic key press.', { selector, key: { type: 'string', description: 'DOM KeyboardEvent key.' } }, ['key']),
  tool('wait_for', 'Wait until a selector and/or text appears.', { selector, text, timeoutMs: number('Timeout in milliseconds.') }),
  tool('call_bound_method', 'Call an explicitly supplied application callback.', {
    method: { type: 'string', description: 'Name of an explicitly registered callback.' },
    args: { type: 'array', description: 'Positional JSON arguments.', items: {} },
  }, ['method', 'args']),
] as const;

/** Create a handler without registering it or accessing browser globals until called. */
export function createAutomationHandler(options: AutomationOptions = {}): (request: AutomationRequest) => Promise<string> {
  const maxResults = bounded(options.maxResults, 50, 1, 200, 'maxResults');
  const maxOutputLength = bounded(options.maxOutputLength, 100000, 256, 1000000, 'maxOutputLength');
  const maxWaitMs = bounded(options.maxWaitMs, 10000, 1, 60000, 'maxWaitMs');
  const commands = Object.create(null) as Record<string, (...args: unknown[]) => unknown | Promise<unknown>>;
  for (const [name, callback] of Object.entries(options.commands ?? {})) {
    if (!/^[A-Za-z][A-Za-z0-9_.-]{0,127}$/.test(name) || typeof callback !== 'function') throw new Error('Invalid automation callback.');
    commands[name] = callback;
  }

  return async request => {
    if (!request || typeof request.command !== 'string' || typeof request.argumentsJson !== 'string' ||
        request.command.length > 128 || request.argumentsJson.length > 1000000) throw new Error('Invalid automation request.');
    const descriptor = automationTools.find(item => item.name === request.command);
    if (!descriptor) throw new Error('Unknown automation command.');
    let args: unknown;
    try { args = JSON.parse(request.argumentsJson); } catch { throw new Error('Invalid automation arguments JSON.'); }
    if (!args || typeof args !== 'object' || Array.isArray(args)) throw new Error('Automation arguments must be an object.');
    const values = args as Args;
    const properties: Record<string, Property> = descriptor.inputSchema.properties;
    for (const [key, value] of Object.entries(values)) {
      if (!properties[key] || (properties[key].type === 'array' ? !Array.isArray(value) : typeof value !== properties[key].type) ||
          typeof value === 'number' && !Number.isFinite(value))
        throw new Error(`Invalid automation argument: ${key}.`);
    }
    for (const key of descriptor.inputSchema.required) if (!(key in values)) throw new Error(`Missing automation argument: ${key}.`);
    if (request.command === 'call_bound_method') {
      const { method, args: parameters } = values;
      if (typeof method !== 'string' || !/^[A-Za-z][A-Za-z0-9_.-]{0,127}$/.test(method) ||
          !Object.hasOwn(commands, method) || !Array.isArray(parameters) || parameters.length > 100)
        throw new Error('Unknown or invalid automation callback.');
      const json = JSON.stringify(await commands[method](...parameters) ?? null);
      if (json.length > maxOutputLength) throw new Error('Automation response exceeds the output limit.');
      return json;
    }
    const doc = options.document ?? globalThis.document;
    if (!doc?.defaultView) throw new Error('Automation requires a live document.');
    const view = doc.defaultView;
    const choose = (key = 'selector') => {
      const value = values[key];
      if (typeof value !== 'string' || !value || value.length > 2048) throw new Error(`Invalid ${key} selector.`);
      return value;
    };
    const query = (css: string): Element[] => {
      const result: Element[] = [];
      const scan = (root: Document | ShadowRoot) => {
        for (const element of root.querySelectorAll(css)) if (result.length < maxResults) result.push(element);
        for (const element of root.querySelectorAll('*')) if (element.shadowRoot) scan(element.shadowRoot);
      };
      try { scan(doc); } catch (error) { throw new Error(`Invalid selector: ${String(error)}`); }
      return result;
    };
    const one = (key = 'selector') => query(choose(key))[0] ?? (() => { throw new Error(`No element matches ${key}.`); })();
    const element = () => values.selector === undefined ? doc.documentElement : one();
    const describe = (el: Element) => {
      const rect = el.getBoundingClientRect();
      return { tag: el.tagName.toLowerCase(), id: el.id, text: (el.textContent ?? '').slice(0, 2048),
        html: el.outerHTML.slice(0, 4096), bounds: { x: rect.x, y: rect.y, width: rect.width, height: rect.height } };
    };
    const mouse = (el: Element, type: string, buttons = 0) => {
      const rect = el.getBoundingClientRect();
      el.dispatchEvent(new view.MouseEvent(type, { bubbles: true, cancelable: true, composed: true,
        clientX: rect.left + rect.width / 2, clientY: rect.top + rect.height / 2, button: 0, buttons }));
    };
    let result: unknown;
    switch (request.command) {
      case 'dom_html': result = element().outerHTML.slice(0, maxOutputLength); break;
      case 'dom_query': result = query(choose()).map(describe); break;
      case 'screenshot_dom': {
        let count = 0;
        const snapshot = (el: Element, depth: number): unknown => {
          count++;
          const children = [...el.children, ...(el.shadowRoot ? [...el.shadowRoot.children] : [])];
          const nested: unknown[] = [];
          if (depth < 8) for (const child of children) {
            if (count >= maxResults) break;
            nested.push(snapshot(child, depth + 1));
          }
          return { ...describe(el), children: nested };
        };
        result = snapshot(element(), 0);
        break;
      }
      case 'mouse_move': { const el = one(); mouse(el, 'mousemove'); result = describe(el); break; }
      case 'mouse_click': {
        const el = one();
        mouse(el, 'mousemove'); mouse(el, 'mousedown', 1);
        if (el instanceof view.HTMLElement) el.focus();
        mouse(el, 'mouseup');
        if (el instanceof view.HTMLElement) el.click(); else mouse(el, 'click');
        result = describe(el); break;
      }
      case 'mouse_drag': {
        const from = one(), to = one('to');
        mouse(from, 'mousemove'); mouse(from, 'mousedown', 1); mouse(to, 'mousemove', 1); mouse(to, 'mouseup');
        result = { from: describe(from), to: describe(to) }; break;
      }
      case 'mouse_scroll': {
        const x = delta(values.x), y = delta(values.y);
        if (values.selector === undefined) view.scrollBy(x, y); else one().scrollBy(x, y);
        result = { x, y }; break;
      }
      case 'keyboard_type': {
        const el = one();
        if (typeof values.text !== 'string' || values.text.length > 10000) throw new Error('Invalid text.');
        if (!(el instanceof view.HTMLElement)) throw new Error('Element is not editable.');
        el.focus();
        if (el instanceof view.HTMLInputElement || el instanceof view.HTMLTextAreaElement) {
          if (el.disabled || el.readOnly || el instanceof view.HTMLInputElement && !['text', 'search', 'email', 'url', 'tel', 'password', 'number'].includes(el.type))
            throw new Error('Element is not a writable text input.');
          const value = (values.clear ? '' : el.value) + values.text;
          const prototype = el instanceof view.HTMLInputElement ? view.HTMLInputElement.prototype : view.HTMLTextAreaElement.prototype;
          Object.getOwnPropertyDescriptor(prototype, 'value')!.set!.call(el, value);
        } else if (el.isContentEditable) el.textContent = (values.clear ? '' : el.textContent ?? '') + values.text;
        else throw new Error('Element is not editable.');
        el.dispatchEvent(new view.Event('input', { bubbles: true, composed: true }));
        el.dispatchEvent(new view.Event('change', { bubbles: true }));
        result = describe(el); break;
      }
      case 'keyboard_press': {
        if (typeof values.key !== 'string' || !values.key || values.key.length > 64) throw new Error('Invalid key.');
        const el = values.selector === undefined ? doc.activeElement ?? doc.body : one();
        el.dispatchEvent(new view.KeyboardEvent('keydown', { key: values.key, bubbles: true, cancelable: true, composed: true }));
        el.dispatchEvent(new view.KeyboardEvent('keyup', { key: values.key, bubbles: true, cancelable: true, composed: true }));
        result = describe(el); break;
      }
      case 'wait_for': {
        if (values.selector === undefined && (typeof values.text !== 'string' || !values.text)) throw new Error('Supply selector or text.');
        const css = values.selector === undefined ? undefined : choose();
        if (typeof values.text === 'string' && values.text.length > 2048) throw new Error('Text is too long.');
        const timeout = bounded(values.timeoutMs, Math.min(5000, maxWaitMs), 0, maxWaitMs, 'timeoutMs');
        const end = Date.now() + timeout;
        for (;;) {
          const matches = css ? query(css) : [doc.documentElement];
          const found = matches.find(el => values.text === undefined || (el.textContent ?? '').includes(values.text as string));
          if (found) { result = describe(found); break; }
          if (Date.now() >= end) throw new Error('Timed out waiting for DOM.');
          await new Promise(resolve => setTimeout(resolve, Math.min(50, Math.max(1, end - Date.now()))));
        }
        break;
      }
      default: throw new Error('Unknown automation command.');
    }
    const json = JSON.stringify(result);
    if (json.length > maxOutputLength) throw new Error('Automation response exceeds the output limit.');
    return json;
  };
}

function bounded(value: unknown, fallback: number, min: number, max: number, name: string): number {
  if (value === undefined) return fallback;
  if (typeof value !== 'number' || !Number.isInteger(value) || value < min || value > max) throw new Error(`Invalid ${name}.`);
  return value;
}

function delta(value: unknown): number {
  if (value === undefined) return 0;
  if (typeof value !== 'number' || !Number.isFinite(value) || Math.abs(value) > 100000) throw new Error('Invalid scroll delta.');
  return value;
}
