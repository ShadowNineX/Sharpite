// GeneratorTests copies this consumer next to a freshly generated pair of bindings.
import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import { runInThisContext } from 'node:vm';
import { desktop, type WindowState } from '#bindings';

type Example<F> =
  F extends (...args: infer A) => Promise<infer R> ? [args: A, reply: R extends void ? null : R] :
  F extends (callback: (event: infer E) => void) => () => void ? [route: string, payload: E] : never;

type Examples<T> = { [G in keyof T]: { [K in keyof T[G]]: Example<T[G][K]> } };

const state: WindowState = {
  name: 'editor', title: 'Åland', x: -840, y: 12, width: 800, height: 600, isVisible: true, isFocused: true,
  isMinimized: false, isMaximized: false, isFullscreen: false, isAlwaysOnTop: true, isResizable: true,
  zoom: 125, canGoBack: true, canGoForward: false,
};
const bounds = { x: 0, y: 0, width: 1280, height: 1024 };
const noArgs: [[], null] = [[], null];

// The mapped type requires one correctly typed example for every declaration.
// The runtime checks the reverse direction, including exports missing from the declarations.
const examples = {
  app: {
    show: noArgs, hide: noArgs, quit: noArgs,
    getInfo: [[], { id: 'test.app', name: 'Example', version: '1.2.3', platform: 'linux',
      architecture: 'x64', runtimeVersion: '11.0', backend: 'Chromium' }],
  },
  windows: {
    list: [[], ['main', 'preview']],
    open: [['preview', '/preview.html', 'Preview', 800, 600], null],
    focus: [['preview'], true], close: [['missing'], false],
  },
  paths: {
    get: [[], { home: '/example', desktop: null, documents: '/example/docs', pictures: null,
      downloads: '/example/downloads', music: null, videos: null,
      appData: '/example/data', localAppData: null, temp: '/example/tmp' }],
  },
  screen: {
    getDisplays: [[], [{ name: 'Display', bounds, workArea: { ...bounds, height: 960 },
      scalePercent: 150, isPrimary: true, isCurrent: false }]],
  },
  window: {
    getState: [[], state],
    setTitle: [['Editor "Å"'], null],
    setSize: [[920, 680], null],
    setMinSize: [[310, 240], null],
    setMaxSize: [[1300, 960], null],
    setPosition: [[-820, 42], null],
    center: noArgs, focus: noArgs, show: noArgs, hide: noArgs, minimize: noArgs, maximize: noArgs,
    restore: noArgs, toggleMaximize: noArgs, close: noArgs,
    setAlwaysOnTop: [[true], null], setResizable: [[false], null], setFullscreen: [[true], null],
    toggleFullscreen: noArgs, setBackdrop: [['mica'], null], setTitleBarTheme: [['system'], null],
    onChanged: ['window.changed', state],
  },
  webView: {
    setZoom: [[135], null], zoomIn: noArgs, zoomOut: noArgs, resetZoom: noArgs,
    goBack: noArgs, goForward: noArgs, reload: noArgs, print: noArgs,
  },
  dialogs: {
    alert: [['Document', 'Changes saved'], null], confirm: [['Exit', 'Close the editor?'], false],
    pickFile: [[{ title: 'Import', extensions: ['zip'], initialDirectory: '/example/downloads' }], null],
    pickFiles: [[{ extensions: ['txt', 'md'] }], ['one.txt', 'two.txt']],
    pickFolder: [[{ initialDirectory: null }], '/example/docs'],
    saveFile: [['draft.md', { title: 'Save as', extensions: ['md'] }], '/example/docs/draft.md'],
  },
  clipboard: { readText: [[], 'Δ'], writeText: [['Line 1\nLine 2'], null], clear: noArgs },
  browser: { openUrl: [['https://example.invalid/path?query=test'], null] },
  notifications: {
    show: [['Saved', 'File saved'], null], send: [['Printed', 'One page'], 'bannerMayBeHidden'],
  },
  theme: { get: [[], 'dark'], onChanged: ['theme.changed', 'light'] },
  files: { acceptsDrops: [[], true], onDropped: ['files.dropped', '/example/docs/test.txt'] },
  activation: {
    getInitialArguments: [[], ['--open', 'new file.txt']], getInitialDeepLinks: [[], ['example://initial']],
    onActivated: ['activation.activated', ['--edit', 'new file.txt']],
    onDeepLink: ['activation.deepLink', 'example://open/2'],
  },
  shortcuts: {
    register: [['Ctrl+Shift+K'], null], unregister: [['Alt+F9'], true],
    onPressed: ['shortcuts.pressed', 'Ctrl+Shift+K'],
  },
  menus: {
    popup: [[[{ label: 'Options', children: [{ id: 'wrap', label: 'Wrap', checked: false },
      { separator: true }, { label: 'Locked', disabled: true }] }]], null],
    onSelected: ['menus.selected', 'wrap'],
  },
  taskbar: {
    setProgress: [[37, 'paused'], null], setIndeterminateProgress: noArgs, clearProgress: noArgs,
    setBadge: [['9+'], null], flash: [[false], null],
  },
  appActions: {
    list: [[], ['compose', 'open']], getInitial: [[], 'compose'],
    setVisible: [[['open']], null], onInvoked: ['appActions.invoked', 'open'],
  },
  settings: {
    read: [['prefs'], { large: true }], write: [['prefs', { large: false, sizes: [1, 2] }], null],
    remove: [['prefs'], true], clear: noArgs,
  },
  storage: { getProfile: [[], 'profile-A'], clear: [['cookies'], null] },
  devTools: { open: noArgs },
  startup: { isEnabled: [[], false], setEnabled: [[false], true] },
  windowState: { save: noArgs, reset: noArgs },
} satisfies Examples<typeof desktop>;

interface Message {
  kind: string;
  name: string;
  id: number;
  documentId: string;
  secret: string;
  data?: unknown;
}

const messages: Message[] = [];
function postMessage(text: string) { messages.push(JSON.parse(text)); }
let deliver: (text: string) => void;
const transports = {
  chromium: { __sharpitePost: postMessage },
  webkit: { webkit: { messageHandlers: { sharpite: { postMessage } } } },
  webview2: { chrome: { webview: {
    postMessage,
    addEventListener(event: string, handler: (message: { data: string }) => void) {
      assert.equal(event, 'message');
      deliver = text => handler({ data: text });
    },
  } } },
};
const transport = process.argv[2] as keyof typeof transports;
const window = { ...transports[transport], get top(): object { return this; } };
Object.assign(globalThis, {
  window, addEventListener() {},
  SHARPITE_ALLOWED: true, SHARPITE_TRACE: false, SHARPITE_RAZOR: false, SHARPITE_BORDERLESS: false,
});
runInThisContext(readFileSync('bridge.js', 'utf8').replace('%%secret%%', 'fixture'));
if (transport !== 'webview2') {
  deliver = (globalThis as typeof globalThis & { __sharpiteReceive: typeof deliver }).__sharpiteReceive;
}
const hello = messages.shift();
assert.equal(hello?.kind, 'hello');
assert.ok(hello.documentId);
const documentId = hello.documentId;
function receive(message: object) { deliver(JSON.stringify({ documentId, ...message })); }

const ids = new Set<number>();
type Invoke = (...args: unknown[]) => Promise<unknown>;
async function checkMethod(name: string, invoke: Invoke, args: unknown[], data: unknown) {
  function start() {
    const pending = invoke(...args);
    assert.equal(messages.length, 1, name);
    const sent = messages.shift()!;
    const id = sent.id;
    assert.ok(Number.isSafeInteger(id) && id > 0 && !ids.has(id), name);
    ids.add(id);
    assert.deepEqual(sent, { kind: 'invoke', name, data: args, id, documentId, secret: 'fixture' }, name);
    return { pending, reply: { kind: 'reply', name, id } };
  }
  const { pending, reply } = start();
  receive({ ...reply, documentId: 'stale', error: 'wrong document' });
  receive({ ...reply, name: name + '.other', error: 'wrong method' });
  receive({ ...reply, error: 'malformed', data });
  receive({ ...reply, data });
  assert.deepEqual(await pending, data, name);

  const denied = start();
  receive({ ...reply, data }); // An earlier response must never satisfy a later call.
  receive({ ...denied.reply, error: 'forbidden' });
  await assert.rejects(denied.pending, { message: 'forbidden' }, name);
}

type Subscribe = (listener: (value: unknown) => void) => () => void;
function checkEvent(name: string, subscribe: Subscribe, data: unknown) {
  const first: unknown[] = [];
  const second: unknown[] = [];
  const stop = subscribe(value => first.push(value));
  const stopSecond = subscribe(value => second.push(value));
  const expected = { name, id: 0, documentId, secret: 'fixture' };
  assert.deepEqual(messages.splice(0), [{ ...expected, kind: 'subscribe' }], name);
  const event = { kind: 'event', name, id: 0, data };
  receive({ ...event, documentId: 'stale' });
  receive({ ...event, name: name + '.other' });
  receive({ ...event, id: 1 });
  receive(event);
  stop();
  stop();
  assert.equal(messages.length, 0, name);
  receive(event);
  stopSecond();
  assert.deepEqual(messages.splice(0), [{ ...expected, kind: 'unsubscribe' }], name);
  receive(event);
  assert.deepEqual(first, [data], name);
  assert.deepEqual(second, [data, data], name);
}

assert.deepEqual(Object.keys(desktop).sort(), Object.keys(examples).sort());
for (const [group, members] of Object.entries(examples)) {
  const api = desktop[group as keyof typeof desktop] as Record<string, Invoke | Subscribe>;
  assert.deepEqual(Object.keys(api).sort(), Object.keys(members).sort(), group);
  for (const [member, [args, data]] of Object.entries(members)) {
    if (typeof args === 'string') checkEvent('desktop:' + args, api[member] as Subscribe, data);
    else await checkMethod('desktop:' + group + '.' + member, api[member] as Invoke, args, data);
  }
}
assert.equal(messages.length, 0);
