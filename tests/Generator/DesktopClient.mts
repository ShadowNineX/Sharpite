// GeneratorTests copies this consumer next to a freshly generated pair of bindings.
import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import { runInThisContext } from 'node:vm';
import { desktop, type WindowState } from '#bindings';

type Example<F> =
  F extends (...args: infer A) => Promise<infer R> ? [args: A, reply: R extends void ? null : R] :
  F extends (callback: (event: infer E) => void) => () => void ? [route: string, payload: E] : never;

type Examples<T> = { [G in keyof T]: { [K in keyof T[G]]: Example<T[G][K]> } };
type SimpleDesktop = Omit<typeof desktop, 'http' | 'webSocket' | 'fs' | 'shell' | 'clipboard' | 'files' | 'image'> & {
  clipboard: Omit<typeof desktop.clipboard, 'readImage' | 'writeImage'>;
  files: Omit<typeof desktop.files, 'onDropTarget'>;
};

const state: WindowState = {
  name: 'editor', title: 'Åland', x: -840, y: 12, width: 800, height: 600, isVisible: true, isFocused: true,
  isMinimized: false, isMaximized: false, isFullscreen: false, isAlwaysOnTop: true, isResizable: true,
  zoom: 125, canGoBack: true, canGoForward: false,
};
const bounds = { x: 0, y: 0, width: 1280, height: 1024 };
const display = { name: 'Display', bounds, workArea: { ...bounds, height: 960 },
  scalePercent: 150, isPrimary: true, isCurrent: false };
const noArgs: [[], null] = [[], null];

// The mapped type requires one correctly typed example for every declaration.
// The runtime checks the reverse direction, including exports missing from the declarations.
const examples = {
  app: {
    show: noArgs, hide: noArgs, quit: noArgs, exit: [[42], null], restart: noArgs,
    getInfo: [[], { id: 'test.app', name: 'Example', version: '1.2.3', platform: 'linux',
      architecture: 'x64', runtimeVersion: '11.0', backend: 'Chromium' }],
    getFrameworkVersion: [[], '0.1.6'],
  },
  os: {
    getInfo: [[], { platform: 'linux', family: 'unix', architecture: 'x64', version: '6.17.0', locale: null,
      newLine: '\n', executableExtension: '' }],
    getHostName: [[], 'desktop-example'],
  },
  windows: {
    list: [[], ['main', 'preview']],
    open: [['preview', '/preview.html', 'Preview', 800, 600], null],
    focus: [['preview'], true], close: [['missing'], false],
  },
  paths: {
    get: [[], { home: '/example', desktop: null, documents: '/example/docs', pictures: null,
      downloads: '/example/downloads', music: null, videos: null,
      appData: '/example/data', localAppData: null, temp: '/example/tmp', resource: '/example/resources' }],
    resolveResource: [['icon.png'], '/example/resources/icon.png'],
    resolveSidecar: [['catalog-info'], '/example/sidecars/catalog-info'],
    resolve: [[['notes', '../report.md'], '/example'], '/example/report.md'],
    join: [[['notes', 'report.md']], 'notes/report.md'],
    normalize: [['notes//./report.md'], 'notes/report.md'],
    dirname: [['notes/report.md'], 'notes'],
    extname: [['.gitignore'], null],
    basename: [['notes/report.md', '.md'], 'report'],
    isAbsolute: [['/example/report.md'], true],
    separator: [[], '/'],
    delimiter: [[], ':'],
  },
  sql: {
    select: [['library', 'entries', {}], [{ id: '1', name: 'Notebook' }]],
    execute: [['library', 'insert', { title: 'Notebook' }], 1],
    executeWithResult: [['library', 'insert', { title: 'Notebook' }], { rowsAffected: 1, lastInsertId: '9007199254740993' }],
  },
  screen: {
    getDisplays: [[], [display]],
    getDisplayAt: [[120, 45], display],
  },
  window: {
    getState: [[], state],
    setTitle: [['Editor "Å"'], null],
    setSize: [[920, 680], null],
    setMinSize: [[310, 240], null],
    setMaxSize: [[1300, 960], null],
    setSizeConstraints: [[{ minWidth: 310, maxHeight: 960 }], null],
    setPosition: [[-820, 42], null],
    center: noArgs, focus: noArgs, show: noArgs, hide: noArgs, minimize: noArgs, maximize: noArgs,
    place: [['bottomRight', true], true],
    restore: noArgs, toggleMaximize: noArgs, close: noArgs,
    setAlwaysOnTop: [[true], null], setResizable: [[false], null], setFullscreen: [[true], null], setDecorations: [[false], null],
    setIgnoreCursorEvents: [[true], null], setFocusable: [[false], null], setVisibleOnAllWorkspaces: [[true], false],
    setTaskbarVisible: [[true], false],
    getInputEnabled: [[], null], setInputEnabled: [[false], false],
    getCursorPosition: [[], { x: -120, y: 50 }], setCursorPosition: [[36.5, 54], true],
    setCursorGrab: [[true], false],
    setCursorIcon: [['crosshair'], true], setCursorVisible: [[false], true],
    getShadow: [[], true], setShadow: [[false], true], startResizeDragging: [['bottomRight'], false],
    getContentProtected: [[], null], setContentProtected: [[true], false],
    getMinimizable: [[], null], setMinimizable: [[false], false],
    getMaximizable: [[], null], setMaximizable: [[false], false],
    getClosable: [[], null], setClosable: [[true], false],
    getAlwaysOnBottom: [[], null], setAlwaysOnBottom: [[true], false],
    setSimpleFullscreen: [[true], true], setFullscreenOnMonitor: [[-1920, 0], false],
    toggleFullscreen: noArgs, setBackdrop: [['mica'], null], setTitleBarTheme: [['system'], null],
    setMacTitleBarStyle: [['visible', { hideTitle: true, extendContent: true }], true],
    getMacEffectiveTheme: [[], 'dark'],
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
    pickFolders: [[{ title: 'Choose folders' }], ['/example/docs', '/example/notes']],
    saveFile: [['draft.md', { title: 'Save as', extensions: ['md'] }], '/example/docs/draft.md'],
    pickFileWithAccess: [[{ extensions: ['txt'] }], { root: 'selection:1', path: 'report.txt', name: 'report.txt', kind: 'file' }],
    pickFilesWithAccess: [[], [{ root: 'selection:1', path: 'report.txt', name: 'report.txt', kind: 'file' }]],
    pickFolderWithAccess: [[{ recursive: true }], { root: 'selection:2', path: '', name: 'docs', kind: 'directory' }],
    pickFoldersWithAccess: [[{ recursive: true }], [
      { root: 'selection:2', path: '', name: 'docs', kind: 'directory' },
      { root: 'selection:4', path: '', name: 'notes', kind: 'directory' },
    ]],
    saveFileWithAccess: [['export.txt'], { root: 'selection:3', path: 'export.txt', name: 'export.txt', kind: 'file' }],
  },
  clipboard: { readText: [[], 'Δ'], writeText: [['Line 1\nLine 2'], null],
    writeHtml: [['<b>Δ</b>', 'Δ'], null], writeSensitiveText: [['test fixture'], null], clear: noArgs },
  browser: { openUrl: [['https://example.invalid/path?query=test'], null] },
  log: {
    trace: [['detail'], null], debug: [['debug'], null],
    info: [['loaded', { file: 'main.ts', line: 12, keyValues: { mode: 'safe' } }], null],
    warn: [['warning'], null], error: [['error'], null], critical: [['critical'], null],
    onEntry: ['log.entry', { timestamp: '2026-12-19T00:00:00Z', level: 'info', category: 'Sharpite.Frontend',
      eventId: 0, eventName: 'Frontend', message: 'loaded', fields: { Window: 'main' } }],
  },
  opener: {
    openPath: [['/example/report.txt'], true], openUrl: [['https://example.invalid/report'], true],
    openPathWith: [['/example/report.txt', 'editor'], true],
    openUrlWith: [['https://example.invalid/report', 'browser'], false],
    reveal: [[['/example/report.txt', '/example/notes.txt']], true],
  },
  notifications: {
    show: [['Saved', 'File saved'], null], send: [['Printed', 'One page'], 'bannerMayBeHidden'],
    getPermission: [[], 'allowed'], requestPermission: [[], 'denied'],
  },
  theme: { get: [[], 'dark'], onChanged: ['theme.changed', 'light'] },
  files: { acceptsDrops: [[], true], onDropped: ['files.dropped', '/example/docs/test.txt'],
    onDragChanged: ['files.dragChanged', { phase: 'enter', x: 16, y: 24, paths: ['/example/docs/test.txt'] }] },
  activation: {
    getInitialArguments: [[], ['--open', 'new file.txt']], getInitialDeepLinks: [[], ['example://initial']],
    getInitialFiles: [[], ['Open file.spdoc']],
    onActivated: ['activation.activated', ['--edit', 'new file.txt']],
    onDeepLink: ['activation.deepLink', 'example://open/2'],
    onFileOpened: ['activation.fileOpened', 'Open file.spdoc'],
  },
  shortcuts: {
    register: [['Ctrl+Shift+K'], null], unregister: [['Alt+F9'], true],
    isRegistered: [['Ctrl+Alt+Shift+F18'], true],
    registerMany: [[['Ctrl+Shift+K', 'Alt+F9']], null],
    unregisterMany: [[['Ctrl+Shift+K', 'Alt+F9']], 2],
    unregisterAll: [[], 1], list: [[], ['Ctrl+Shift+K']],
    onPressed: ['shortcuts.pressed', 'Ctrl+Shift+K'],
    onReleased: ['shortcuts.released', 'Ctrl+Shift+K'],
  },
  menus: {
    popup: [[[{ label: 'Options', children: [{ label: 'Text layout', sectionHeader: true },
      { id: 'wrap', label: 'Wrap', checked: false },
      { separator: true }, { label: 'Locked', disabled: true }] }]], null],
    onSelected: ['menus.selected', 'wrap'],
  },
  taskbar: {
    setProgress: [[37, 'paused'], null], setIndeterminateProgress: noArgs, clearProgress: noArgs,
    setBadge: [['9+'], null], setOverlayIcon: [['busy'], true], flash: [[false], null],
    requestUserAttention: [['critical'], true],
  },
  appActions: {
    list: [[], ['compose', 'open']], getInitial: [[], 'compose'],
    setVisible: [[['open']], null], onInvoked: ['appActions.invoked', 'open'],
  },
  settings: {
    read: [['prefs'], { large: true }], write: [['prefs', { large: false, sizes: [1, 2] }], null],
    remove: [['prefs'], true], clear: noArgs,
  },
  stores: {
    list: [[], ['preferences']],
    read: [['preferences', 'theme'], 'dark'],
    has: [['preferences', 'theme'], true],
    entries: [['preferences'], { theme: 'dark', editor: { tabs: true } }],
    write: [['preferences', 'theme', 'light'], null],
    remove: [['preferences', 'theme'], true],
    clear: [['preferences'], null], reset: [['preferences'], null], save: [['preferences'], null],
    reload: [['preferences', true], null],
    onChanged: ['stores.changed', { store: 'preferences', updated: { theme: 'light' }, removed: ['obsolete'] }],
  },
  storage: { getProfile: [[], 'profile-A'], clear: [['cookies'], null], clearAll: noArgs },
  devTools: { open: noArgs },
  startup: { isEnabled: [[], false], setEnabled: [[false], true] },
  windowState: { save: noArgs, restore: [[], true], reset: noArgs },
  updater: {
    isAvailable: [[], true], check: [[], { id: 'release-id', version: '2.0.0', notes: null, size: 1024 }],
    download: [['release-id'], null], discard: [['release-id'], null], install: [['release-id'], null],
    onProgress: ['updater.progress', { id: 'release-id', received: 512, total: 1024 }],
  },
} satisfies Examples<SimpleDesktop>;

const textEntry = { name: 'hello.txt', kind: 'file', size: 2, modified: '2026-12-19T00:00:00Z' } as const;
const fileExamples = {
  restoreSelections: [[], [{ id: 'selection-id', name: 'report.txt', kind: 'file', selection: null }]],
  forgetSelection: [['selection-id'], true],
  roots: [[], ['work']], stat: [['work', 'hello.txt'], textEntry],
  readDir: [['work', ''], [textEntry]], readTextFile: [['work', 'hello.txt'], 'hi'],
  assetUrl: [['work', 'hello.txt'], 'https://sharpite-assets.localhost/example'],
  revokeAssetUrl: [['https://sharpite-assets.localhost/example'], true],
  writeTextFile: [['work', 'hello.txt', 'hi', 'create'], null],
  mkdir: [['work', 'folder/subfolder', true], null],
  truncate: [['work', 'hello.txt', 1], null],
  copyFile: [['work', 'hello.txt', 'copy.txt', true], null],
  rename: [['work', 'copy.txt', 'bye.txt'], null], remove: [['work', 'bye.txt'], true],
} satisfies Examples<{fs: Omit<typeof desktop.fs, 'readFile' | 'writeFile' | 'readChunks' | 'watch' | 'open'>}>['fs'];

interface Message {
  sequence?: number;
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
const dropAttributes = new Set<string>();
const dropTarget = {
  id: 'import', classList: ['upload'],
  setAttribute: (name: string) => dropAttributes.add(name),
  removeAttribute: (name: string) => dropAttributes.delete(name),
};
Object.assign(globalThis, {
  window, addEventListener() {},
  document: { defaultView: { devicePixelRatio: 2 }, elementFromPoint: (x: number, y: number) => {
    assert.deepEqual([x, y], [8, 12]);
    return { closest: (selector: string) => selector === '[data-file-drop-target]' ? dropTarget : null };
  } },
  SHARPITE_ALLOWED: true, SHARPITE_TRACE: false, SHARPITE_RAZOR: false, SHARPITE_BORDERLESS: false,
  SHARPITE_WINDOW_CONTROLS: false,
  SHARPITE_RAW_UPLOAD: false, SHARPITE_MESSAGE_PORT: false,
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

assert.deepEqual(Object.keys(desktop).sort(), [...Object.keys(examples), 'http', 'webSocket', 'fs', 'shell', 'image'].sort());
for (const [group, members] of Object.entries(examples)) {
  const api = desktop[group as keyof typeof desktop] as Record<string, Invoke | Subscribe>;
  const extraMembers = group === 'clipboard' ? ['readImage', 'writeImage'] : group === 'files' ? ['onDropTarget'] : [];
  assert.deepEqual(Object.keys(api).sort(), [...Object.keys(members), ...extraMembers].sort(), group);
  for (const [member, [args, data]] of Object.entries(members)) {
    if (typeof args === 'string') checkEvent('desktop:' + args, api[member] as Subscribe, data);
    else await checkMethod('desktop:' + group + '.' + member, api[member] as Invoke, args, data);
  }
}
const dropEvents: unknown[] = [];
const stopDrop = desktop.files.onDropTarget(event => dropEvents.push(event));
const dragName = 'desktop:files.dragChanged';
const dragPayload = { x: 16, y: 24, paths: ['/example/docs/test.txt'] };
assert.deepEqual(messages.splice(0).map(message => [message.kind, message.name]), [['subscribe', dragName]]);
receive({ kind: 'event', name: dragName, id: 0, data: { phase: 'enter', ...dragPayload } });
assert.ok(dropAttributes.has('data-file-drop-hover'));
receive({ kind: 'event', name: dragName, id: 0, data: { phase: 'drop', ...dragPayload } });
assert.equal(dropAttributes.size, 0);
assert.deepEqual(dropEvents, [{ x: 8, y: 12, paths: dragPayload.paths, target: { id: 'import', classes: ['upload'] } }]);
stopDrop();
assert.deepEqual(messages.splice(0).map(message => [message.kind, message.name]), [['unsubscribe', dragName]]);
await checkClipboardImages();
await checkDesktopImages();

async function checkDesktopImages() {
  assert.deepEqual(Object.keys(desktop.image).sort(), ['fromBytes', 'fromFile', 'fromRgba']);
  const backing = Uint8Array.of(99, 11, 22, 33, 255, 88);
  const view = new DataView(backing.buffer, 1, 4);
  const rgba = Uint8Array.of(11, 22, 33, 255);
  const copied = desktop.image.fromRgba(1, 1, view);
  assert.deepEqual(copied, { width: 1, height: 1, rgba: rgba.buffer });
  assert.equal(messages.length, 0);

  const header = Buffer.alloc(8);
  header.writeInt32LE(1, 0);
  header.writeInt32LE(1, 4);
  async function check(pending: Promise<{ width: number; height: number; rgba: ArrayBuffer }>,
    name: string, args: string[], binary?: string) {
    const sent = messages.shift()!;
    assert.equal(sent.kind, 'stream');
    assert.equal(sent.name, name);
    assert.deepEqual(sent.data, args);
    assert.equal((sent as Message & { binary?: string }).binary, binary);
    for (const [index, bytes] of [header, rgba].entries()) {
      receive({ kind: 'stream-item', name, id: sent.id, sequence: index + 1,
        binary: 'base64', data: Buffer.from(bytes).toString('base64') });
      await new Promise<void>(resolve => setImmediate(resolve));
      const next = messages.shift()!;
      assert.equal(next.kind, 'stream-next');
      assert.equal(next.name, name);
      assert.equal(next.id, sent.id);
      assert.equal(next.sequence, index + 2);
    }
    receive({ kind: 'reply', name, id: sent.id, data: null });
    assert.deepEqual(await pending, { width: 1, height: 1, rgba: rgba.buffer });
    assert.equal(messages.length, 0);
  }
  await check(desktop.image.fromBytes(view), 'desktop:image.fromBytes', [Buffer.from(rgba).toString('base64')], 'base64');
  backing.fill(0);
  assert.deepEqual(copied.rgba, rgba.buffer);
  await check(desktop.image.fromFile('work', 'sample.png'), 'desktop:image.fromFile', ['work', 'sample.png']);
}

async function checkClipboardImages() {
  const readName = 'desktop:clipboard.readImage';
  const beginName = 'desktop:clipboard.beginImageWrite';
  const chunkName = 'desktop:clipboard.writeImageChunk';
  const abortName = 'desktop:clipboard.abortImageWrite';

  function sent(kind: string, name: string) {
    assert.equal(messages.length, 1, name);
    const message = messages.shift()!;
    assert.equal(message.kind, kind, name);
    assert.equal(message.name, name);
    return message;
  }

  function reply(message: Message, data: unknown) {
    receive({ kind: 'reply', name: message.name, id: message.id, data });
  }

  const reading = desktop.clipboard.readImage();
  const read = sent('stream', readName);
  assert.deepEqual(read.data, []);
  const header = Buffer.alloc(8);
  header.writeInt32LE(2, 0);
  header.writeInt32LE(1, 4);
  const pixels = Uint8Array.of(255, 0, 0, 255, 0, 20, 200, 127);
  for (const [index, bytes] of [header, pixels.subarray(0, 4), pixels.subarray(4)].entries()) {
    receive({ kind: 'stream-item', name: readName, id: read.id, sequence: index + 1,
      binary: 'base64', data: Buffer.from(bytes).toString('base64') });
    await new Promise<void>(resolve => setImmediate(resolve));
    const next = sent('stream-next', readName);
    assert.equal(next.id, read.id);
    assert.equal(next.sequence, index + 2);
  }
  reply(read, null);
  assert.deepEqual(await reading, { width: 2, height: 1, rgba: pixels.buffer });

  const missing = desktop.clipboard.readImage();
  reply(sent('stream', readName), null);
  assert.equal(await missing, null);

  const width = 512;
  const height = 257;
  const storage = new Uint8Array(width * height * 4 + 2);
  const source = storage.subarray(1, -1);
  source.set(pixels);
  source.set(pixels, source.length - pixels.length);
  const snapshot = source.slice();
  const writing = desktop.clipboard.writeImage(width, height, source);
  storage.fill(5);
  const begin = sent('invoke', beginName);
  assert.deepEqual(begin.data, [width, height]);
  const ticket = 'a'.repeat(32);
  reply(begin, ticket);
  const chunkLimit = 512 * 1024;
  for (const offset of [0, chunkLimit]) {
    await new Promise<void>(resolve => setImmediate(resolve));
    const chunk = sent('invoke', chunkName);
    assert.deepEqual(chunk.data, [ticket, offset, Buffer.from(snapshot.subarray(offset, offset + chunkLimit)).toString('base64')]);
    reply(chunk, null);
  }
  await writing;
  assert.equal(messages.length, 0);

  const rejected = desktop.clipboard.writeImage(2, 1, pixels.buffer);
  const denied = assert.rejects(rejected, { message: 'forbidden' });
  reply(sent('invoke', beginName), ticket);
  await new Promise<void>(resolve => setImmediate(resolve));
  const failed = sent('invoke', chunkName);
  receive({ kind: 'reply', name: failed.name, id: failed.id, error: 'forbidden' });
  await denied;
  const aborted = sent('invoke', abortName);
  assert.deepEqual(aborted.data, [ticket]);
  reply(aborted, null);
}

const updateAbort = new AbortController();
const download = desktop.updater.download('release-id', updateAbort.signal);
const downloadRequest = messages.shift()!;
assert.deepEqual(downloadRequest.data, ['release-id']);
updateAbort.abort();
assert.deepEqual(messages.splice(0).map(message => [message.kind, message.id]), [['cancel', downloadRequest.id]]);
await assert.rejects(download, { name: 'AbortError' });

assert.deepEqual(Object.keys(desktop.shell).sort(), ['execute', 'spawn']);
const launching = desktop.shell.spawn('converter', { args: ['a file.txt'] });
const launch = messages.shift()!;
assert.equal(launch.kind, 'stream');
assert.equal(launch.name, 'desktop:shell.spawn');
assert.deepEqual(launch.data, ['converter', ['a file.txt']]);
const processItem = { kind: 'stream-item', name: launch.name, id: launch.id };
const commandId = 'c'.repeat(32);
receive({ ...processItem, sequence: 1, data: { id: commandId, pid: 123 } });
const spawned = await launching;
assert.equal(spawned.pid, 123);
const writing = spawned.write(new Uint8Array([0, 42, 0]).subarray(1, 2));
await new Promise<void>(resolve => setImmediate(resolve));
const write = messages.shift()!;
assert.equal(write.name, 'desktop:shell.write');
assert.deepEqual(write.data, [commandId, 'Kg==']);
receive({ kind: 'reply', name: write.name, id: write.id, data: null });
await writing;
const stdout = spawned.events.next();
assert.equal(messages.shift()?.sequence, 2);
receive({ ...processItem, sequence: 2, binary: 'base64', data: 'ACo=' });
assert.deepEqual(await stdout, { done: false, value: { type: 'stdout', data: new Uint8Array([42]) } });
const exited = spawned.events.next();
assert.equal(messages.shift()?.sequence, 3);
receive({ ...processItem, sequence: 3, data: { exitCode: 17 } });
assert.deepEqual(await exited, { done: false, value: { type: 'exit', code: 17 } });
assert.deepEqual(await spawned.events.next(), { done: true, value: undefined });
assert.equal(messages.shift()?.kind, 'cancel');

const executing = desktop.shell.execute('converter');
const execute = messages.shift()!;
assert.equal(execute.name, 'desktop:shell.execute');
assert.equal(execute.kind, 'stream');
assert.deepEqual(execute.data, ['converter', []]);
const executeItem = { kind: 'stream-item', name: execute.name, id: execute.id };
receive({ ...executeItem, sequence: 1, data: { id: null, pid: 123 } });
await new Promise<void>(resolve => setImmediate(resolve));
assert.equal(messages.shift()?.sequence, 2);
receive({ ...executeItem, sequence: 2, binary: 'base64', data: 'ASs=' });
await new Promise<void>(resolve => setImmediate(resolve));
assert.equal(messages.shift()?.sequence, 3);
receive({ ...executeItem, sequence: 3, data: { exitCode: 0 } });
assert.deepEqual(await executing, { code: 0, stdout: new Uint8Array(), stderr: new Uint8Array([43]) });
assert.equal(messages.shift()?.kind, 'cancel');

assert.deepEqual(Object.keys(desktop.http).sort(), ['downloadFile', 'fetch', 'uploadFile']);
const pending: Promise<Response> = desktop.http.fetch(new URL('https://api.example.invalid/info'), { method: 'HEAD' });
await new Promise<void>(resolve => setImmediate(resolve));
const request = messages.shift()!;
assert.equal(request.name, 'desktop:http.fetch');
assert.equal(request.kind, 'stream');
assert.deepEqual(request.data, [{ url: 'https://api.example.invalid/info', method: 'HEAD', headers: [], hasBody: false, redirect: 'follow' }, '']);
receive({ name: request.name, id: request.id, kind: 'stream-item', sequence: 1,
  data: { status: 204, statusText: '', headers: [], hasBody: false, redirected: false, url: 'https://api.example.invalid/info' } });
const response = await pending;
assert.equal(response.url, 'https://api.example.invalid/info');
assert.equal(response.status, 204);
assert.equal(response.body, null);
assert.equal(messages.shift()?.kind, 'cancel');
assert.equal(messages.length, 0);

const fileUploadProgress: number[] = [];
const transferring = desktop.http.uploadFile('work', 'report.txt', 'https://api.example.invalid/upload', {
  method: 'PUT', onProgress: part => fileUploadProgress.push(part.transferred),
});
const transfer = messages.shift()!;
assert.equal(transfer.name, 'desktop:http.uploadFile');
assert.equal(transfer.kind, 'stream');
assert.deepEqual(transfer.data, ['work', 'report.txt', { url: 'https://api.example.invalid/upload', method: 'PUT',
  headers: [], redirect: 'follow' }]);
const transferItem = { kind: 'stream-item', name: transfer.name, id: transfer.id };
receive({ ...transferItem, sequence: 1, data: { transferred: 4, total: 4, delta: 4, bytesPerSecond: 100, attempt: 1 } });
await new Promise<void>(resolve => setImmediate(resolve));
assert.equal(messages.shift()?.sequence, 2);
receive({ ...transferItem, sequence: 2, data: { status: 201, url: 'https://api.example.invalid/upload', bytes: 4, charset: 'latin1' } });
await new Promise<void>(resolve => setImmediate(resolve));
assert.equal(messages.shift()?.sequence, 3);
receive({ ...transferItem, sequence: 3, binary: 'base64', data: '6Q==' });
await new Promise<void>(resolve => setImmediate(resolve));
assert.equal(messages.shift()?.sequence, 4);
receive({ kind: 'reply', name: transfer.name, id: transfer.id, data: null });
assert.deepEqual(await transferring, { status: 201, url: 'https://api.example.invalid/upload', bytes: 4, responseText: 'é' });
assert.deepEqual(fileUploadProgress, [4]);

const downloading = desktop.http.downloadFile('work', 'result.txt', 'https://api.example.invalid/export', { body: 'query' });
const downloadFile = messages.shift()!;
assert.equal(downloadFile.name, 'desktop:http.downloadFile');
assert.equal(downloadFile.kind, 'stream');
assert.deepEqual(downloadFile.data, ['work', 'result.txt', { body: 'query', replace: true, url: 'https://api.example.invalid/export',
  headers: [['content-type', 'text/plain;charset=UTF-8']], redirect: 'follow' }]);
receive({ kind: 'reply', name: downloadFile.name, id: downloadFile.id, error: 'transfer_http_404' });
await assert.rejects(downloading, { message: 'transfer_http_404' });

assert.deepEqual(Object.keys(desktop.webSocket), ['connect']);
const connecting = desktop.webSocket.connect('wss://api.example.invalid/events', { protocols: ['events'] });
const socketRequest = messages.shift()!;
assert.equal(socketRequest.name, 'desktop:webSocket.connect');
assert.equal(socketRequest.kind, 'stream');
assert.deepEqual(socketRequest.data, [{ url: 'wss://api.example.invalid/events', headers: [], protocols: ['events'] }]);
const socketReply = { name: socketRequest.name, id: socketRequest.id, kind: 'stream-item' };
receive({ ...socketReply, sequence: 1, data: { id: 'socket', protocol: 'events' } });
const socket = await connecting;
assert.equal(socket.protocol, 'events');
const reading = socket.messages.next();
assert.equal(messages.shift()?.kind, 'stream-next');
receive({ ...socketReply, sequence: 2, data: 'message' });
assert.deepEqual(await reading, { done: false, value: { type: 'text', data: 'message' } });
const sending = socket.send('reply');
await new Promise<void>(resolve => setImmediate(resolve));
const send = messages.shift()!;
assert.equal(send.name, 'desktop:webSocket.sendText');
assert.deepEqual(send.data, ['socket', 'reply']);
receive({ name: send.name, id: send.id, kind: 'reply', data: null });
await sending;
const bytes = new Uint8Array([0, 1, 2, 0]);
const binary = socket.send(bytes.subarray(1, -1));
bytes.fill(5);
await new Promise<void>(resolve => setImmediate(resolve));
const sendBinary = messages.shift()!;
assert.equal(sendBinary.name, 'desktop:webSocket.sendBinary');
assert.deepEqual(sendBinary.data, ['socket', 'AQI=']);
receive({ name: sendBinary.name, id: sendBinary.id, kind: 'reply', data: null });
await binary;
const receivingClose = socket.messages.next();
assert.equal(messages.shift()?.kind, 'stream-next');
receive({ ...socketReply, sequence: 3, data: { code: 1000, reason: 'complete' } });
assert.deepEqual(await receivingClose, { done: false, value: { type: 'close', code: 1000, reason: 'complete' } });
assert.equal(messages.shift()?.kind, 'cancel');
assert.equal((await socket.messages.next()).done, true);
assert.equal(messages.length, 0);

assert.deepEqual(Object.keys(desktop.fs).sort(), [...Object.keys(fileExamples), 'readFile', 'writeFile', 'readChunks', 'watch', 'open'].sort());
for (const [member, [args, data]] of Object.entries(fileExamples))
  await checkMethod('desktop:fs.' + member, desktop.fs[member as keyof typeof fileExamples] as Invoke, args, data);

const fileReading = desktop.fs.readFile('work', 'hello.txt');
const fileRead = messages.shift()!;
assert.equal(fileRead.name, 'desktop:fs.readFile');
receive({ name: fileRead.name, id: fileRead.id, kind: 'reply', data: 'aGk=', binary: 'base64' });
assert.equal(new TextDecoder().decode(await fileReading), 'hi');

const fileWriting = desktop.fs.writeFile('work', 'hello.txt', new Uint8Array([0, 104, 105, 0]).subarray(1, 3), 'create');
const fileWrite = messages.shift()!;
assert.equal(fileWrite.name, 'desktop:fs.writeFile');
assert.deepEqual(fileWrite.data, ['work', 'hello.txt', 'aGk=', 'create']);
receive({ name: fileWrite.name, id: fileWrite.id, kind: 'reply', data: null });
await fileWriting;

const chunks = desktop.fs.readChunks('work', 'hello.txt');
const pendingChunk = chunks.next();
const stream = messages.shift()!;
assert.equal(stream.name, 'desktop:fs.readChunks');
assert.equal(stream.kind, 'stream');
receive({ name: stream.name, id: stream.id, kind: 'stream-item', sequence: 1, data: 'aGk=', binary: 'base64' });
const chunk = await pendingChunk;
assert.equal(new TextDecoder().decode(chunk.value as ArrayBuffer), 'hi');
await chunks.return?.();
assert.equal(messages.shift()?.kind, 'cancel');

const watcher = desktop.fs.watch('work', '', true);
const ready = watcher.next();
const subscription = messages.shift()!;
assert.equal(subscription.name, 'desktop:fs.watch');
assert.equal(subscription.kind, 'stream');
assert.deepEqual(subscription.data, ['work', '', true]);
receive({ name: subscription.name, id: subscription.id, kind: 'stream-item', sequence: 1,
  data: { kind: 'ready', path: '', oldPath: null } });
assert.deepEqual(await ready, { done: false, value: { kind: 'ready', path: '', oldPath: null } });
await watcher.return?.();
assert.equal(messages.shift()?.kind, 'cancel');
assert.equal(messages.length, 0);

const groupedWatch = desktop.fs.watch('work', ['report.txt', 'logs'] as const, { recursive: true, debounceMs: 150 });
const groupedReady = groupedWatch.next();
const watchGroup = messages.shift()!;
assert.equal(watchGroup.name, 'desktop:fs.watch');
assert.equal(watchGroup.kind, 'stream');
assert.deepEqual(watchGroup.data, ['work', ['report.txt', 'logs'], { recursive: true, debounceMs: 150 }]);
receive({ name: watchGroup.name, id: watchGroup.id, kind: 'stream-item', sequence: 1,
  data: { kind: 'ready', path: '', oldPath: null } });
assert.deepEqual(await groupedReady, { done: false, value: { kind: 'ready', path: '', oldPath: null } });
await groupedWatch.return?.();
assert.equal(messages.shift()?.kind, 'cancel');
assert.equal(messages.length, 0);

const openingFile = desktop.fs.open('work', 'hello.txt', { access: 'readWrite', create: 'ifMissing', append: true });
const openFile = messages.shift()!;
assert.equal(openFile.kind, 'stream');
assert.equal(openFile.name, 'desktop:fs.open');
assert.deepEqual(openFile.data, ['work', 'hello.txt', { access: 'readWrite', create: 'ifMissing', append: true }]);
receive({ name: openFile.name, id: openFile.id, kind: 'stream-item', sequence: 1, data: 'file-handle' });
const handle = await openingFile;
const seekingFile: Promise<number> = handle.seek(1, 'end');
const queuedData = Uint8Array.of(0, 7, 8, 0);
const writingFile = handle.write(queuedData.subarray(1, 3));
queuedData.fill(0);
const closingFile = handle.close();
await new Promise<void>(resolve => setImmediate(resolve));
const seekFile = messages.shift()!;
assert.equal(seekFile.name, 'desktop:fs.handleSeek');
assert.deepEqual(seekFile.data, ['file-handle', 1, 'end']);
assert.equal(messages.length, 0);
receive({ name: seekFile.name, id: seekFile.id, kind: 'reply', data: 3 });
assert.equal(await seekingFile, 3);
await new Promise<void>(resolve => setImmediate(resolve));
const writeHandle = messages.shift()!;
assert.equal(writeHandle.name, 'desktop:fs.handleWrite');
assert.deepEqual(writeHandle.data, ['file-handle', 'Bwg=']);
receive({ name: writeHandle.name, id: writeHandle.id, kind: 'reply', data: null });
await writingFile;
await new Promise<void>(resolve => setImmediate(resolve));
assert.equal(messages.shift()?.kind, 'stream-next');
receive({ name: openFile.name, id: openFile.id, kind: 'reply', data: null });
await closingFile;
await assert.rejects(handle.read(1), /fs_closed/);
assert.equal(messages.length, 0);
