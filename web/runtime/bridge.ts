import { readHostMessage, type HostMessage } from './protocol';
import { installWindowControls } from './window';
import { fetchThroughHost, type HttpRequestOptions } from './http';
import { connectThroughHost, type WebSocketOptions } from './websocket';
import { openFileHandle } from './file-handle';
import { executeCommand, spawnCommand, type ShellOptions } from './shell';
import { downloadFileThroughHost, uploadFileThroughHost, type FileDownloadOptions, type FileUploadOptions } from './file-transfer';
import { readClipboardImage, writeClipboardImage } from './clipboard';
import { imageBytes, imageFromRgba, readDecodedImage } from './image';
import { createServerPipe } from './server';
import { createFileDropTargets, installBrowserFileDrops, type FileDropTarget } from './file-drop';

// Bundled as a classic script. The host substitutes these constants for each window.
declare const SHARPITE_ALLOWED: boolean;
declare const SHARPITE_RAZOR: boolean;
declare const SHARPITE_TRACE: boolean;
declare const SHARPITE_BORDERLESS: boolean;
declare const SHARPITE_WINDOW_CONTROLS: boolean;
declare const SHARPITE_RAW_UPLOAD: boolean;
declare const SHARPITE_MESSAGE_PORT: boolean;
declare const SHARPITE_SERVER: boolean;
declare const SHARPITE_BROWSER_FILE_DROPS: boolean;

interface HostPipe {
  postMessage(text: string): void;
  postMessageWithAdditionalObjects?(text: string, objects: File[]): void;
  addEventListener?(event: "message", handler: (event: MessageEvent<string>) => void): void;
}
type Callback = (payload: unknown) => unknown;

function createPortPipe(secret: string): HostPipe {
  const queue: string[] = [];
  let queuedChars = 0;
  let port: MessagePort | undefined;
  return {
    postMessage(text) {
      if (text.length > 2_000_000) throw new Error('message_too_large');
      if (port) {
        port.postMessage(text);
        return;
      }
      if (queue.length >= 512 || queuedChars + text.length > 4_000_000) throw new Error('bridge_queue_full');
      queue.push(text);
      queuedChars += text.length;
    },
    addEventListener(_, receive) {
      const connect = (event: MessageEvent) => {
        // Android delivers the native transfer only to the local main frame.
        if (!event.isTrusted || event.data !== `sharpite:port:${secret}` || event.ports.length !== 1) return;
        window.removeEventListener('message', connect);
        port = event.ports[0];
        port.addEventListener('message', receive);
        port.start();
        for (const text of queue) port.postMessage(text);
        queue.length = 0;
        queuedChars = 0;
      };
      window.addEventListener('message', connect);
    }
  };
}

type BinaryMessage = Extract<HostMessage, { binary: string }>;
type StreamMessage = Extract<HostMessage, { kind: 'stream-item' }>;
interface Upload {
  body?: Uint8Array<ArrayBuffer>;
  controller: AbortController;
  fail: () => void;
}
interface PendingInvocation {
  name: string;
  upload?: Upload;
}
interface PendingCall extends PendingInvocation {
  resolve: (value: unknown) => void;
  reject: (error: Error) => void;
  clean: () => void;
  binary?: AbortController;
}
interface PendingStream extends PendingInvocation {
  item: (message: StreamMessage) => void;
  finish: (error?: Error) => void;
}
interface StreamRead {
  resolve: (result: IteratorResult<unknown, void>) => void;
  reject: (error: Error) => void;
  timer: number;
  binary?: AbortController;
}

(() => {
  "use strict";
  if (window !== window.top || !SHARPITE_ALLOWED) return;
  const isServer = typeof SHARPITE_SERVER !== 'undefined' && SHARPITE_SERVER;
  const secret = "%%secret%%";
  const native = window as Window & {
    __sharpitePost?: (text: string) => void;
    navigation?: EventTarget;
    chrome?: { webview?: HostPipe };
    webkit?: { messageHandlers: { sharpite: HostPipe } };
  };
  // Chromium can commit about:blank without a network request. Preserve the
  // current page and pending calls when it tries to navigate to a special URL.
  if (!isServer && native.__sharpitePost) native.navigation?.addEventListener("navigate", event => {
    const { destination } = event as Event & { destination: { url: string } };
    if (!/^https?:/i.test(destination.url)) event.preventDefault();
  });
  const serverPipe = isServer ? createServerPipe(location, WebSocket, window) : undefined;
  const pipe: HostPipe | undefined = serverPipe ?? (SHARPITE_MESSAGE_PORT ? createPortPipe(secret)
    : native.__sharpitePost ? { postMessage: native.__sharpitePost }
      : native.chrome?.webview ?? native.webkit?.messageHandlers.sharpite);
  if (!pipe) return;
  const send = pipe.postMessage.bind(pipe);
  const newDocumentId = () => Array.from(crypto.getRandomValues(new Uint32Array(4))).join("-");
  let documentId = newDocumentId();
  const pending = new Map<number, PendingCall>();
  const streams = new Map<number, PendingStream>();
  const bindingErrors = new WeakSet<Error>();
  const subscriptions = new Map<string, Map<Callback, symbol>>();
  let fileDropTargets: ReturnType<typeof createFileDropTargets> | undefined;
  const requests = new Map<string, Callback>();
  let nextId = 0;
  let serverDisconnected = false;
  let razor: ((value: string) => void) | undefined;
  const post = (kind: string, name: string, data?: unknown, id = 0, omitted?: string, sequence?: number,
    binary?: string, binaryLength?: number) =>
    send(JSON.stringify({ kind, name, data, id, documentId, secret, omitted, sequence, binary, binaryLength }));
  if (typeof SHARPITE_BROWSER_FILE_DROPS !== 'undefined' && SHARPITE_BROWSER_FILE_DROPS &&
      !isServer && pipe === native.chrome?.webview && typeof pipe.postMessageWithAdditionalObjects === 'function') {
    const sendDrop = pipe.postMessageWithAdditionalObjects.bind(pipe);
    installBrowserFileDrops(window, files => sendDrop('sharpite:file-drop:' +
      JSON.stringify({ kind: 'file-drop', name: '', id: 0, documentId, secret }), files));
  }
  const omissionMask = (args: unknown[]) =>
    args.includes(undefined) ? args.map(value => value === undefined ? '1' : '0').join('') : undefined;
  const callsFull = () => pending.size + streams.size >= 256;
  const windowControls = !isServer && (SHARPITE_BORDERLESS || SHARPITE_WINDOW_CONTROLS)
    ? installWindowControls(post, Boolean(native.chrome?.webview || (native.__sharpitePost && navigator.platform.startsWith('Win'))), SHARPITE_BORDERLESS)
    : undefined;
  if (SHARPITE_TRACE) {
    const report = (message: string) => { if (!serverDisconnected) post("clientError", "", message.slice(0, 2048)); };
    addEventListener("error", event => {
      const file = event.filename?.split(/[?#]/, 1)[0]?.split("/").pop();
      report(file ? `${file}(${event.lineno},${event.colno}): ${event.message}` : event.message);
    });
    addEventListener("unhandledrejection", event => report(`Unhandled rejection: ${String(event.reason)}`));
  }
  const replyError = (message: Extract<HostMessage, { kind: 'reply'; error: string }>) => {
    if (!('data' in message)) return new Error(message.error);
    const { type, code, message: description, details } = message.data;
    const failure = Object.assign(new Error(description), { name: type, code, details });
    bindingErrors.add(failure);
    return failure;
  };
  const privateFetch: RequestInit = { cache: 'no-store', credentials: 'omit', redirect: 'error', referrerPolicy: 'no-referrer' };
  function privateAssetUrl(path: string) {
    // Resolve against the live document URL even when the page sets a <base> tag.
    const url = new URL(path, location.href);
    if (!((url.protocol === 'https:' && url.host === 'sharpite.localhost') ||
        (url.protocol === 'sharpite:' && url.host === 'localhost'))) throw new Error('binary_unavailable');
    return url;
  }

  function sendInvocation(kind: string, call: PendingInvocation, id: number, args: unknown[],
    index: number | undefined, fail: () => void) {
    const omitted = omissionMask(args);
    if (index === undefined) {
      post(kind, call.name, args, id, omitted);
      return;
    }
    const value = args[index];
    if (!(value instanceof ArrayBuffer) && !(value instanceof Uint8Array))
      throw new TypeError('Expected an ArrayBuffer or Uint8Array');
    const length = value.byteLength;
    const raw = SHARPITE_RAW_UPLOAD;
    if (length > (raw ? 16 : 0.5) * 1024 * 1024) throw new Error('binary_limit');
    const bytes = value instanceof Uint8Array ? new Uint8Array(value) : new Uint8Array(value.slice(0));
    const payload = args.slice();
    if (raw) {
      call.upload = { body: bytes, controller: new AbortController(), fail };
      payload[index] = null;
    } else {
      let characters = '';
      for (let offset = 0; offset < length; offset += 8192)
        characters += String.fromCharCode(...bytes.subarray(offset, offset + 8192));
      payload[index] = btoa(characters);
    }
    post(kind, call.name, payload, id, omitted, undefined, raw ? 'upload' : 'base64', length);
  }

  async function sendBinary(ticket: string, upload: Upload) {
    const body = upload.body;
    if (!body) return;
    upload.body = undefined;
    try {
      const response = await fetch(privateAssetUrl(`/_sharpite/upload/${ticket}`), {
        ...privateFetch, method: 'POST', body, signal: upload.controller.signal,
      });
      if (!response.ok) throw new Error('binary_unavailable');
    } catch {
      if (!upload.controller.signal.aborted) upload.fail();
    }
  }

  async function readBinary(message: BinaryMessage, signal: AbortSignal) {
    if (message.binary === 'base64') {
      const decoded = atob(message.data);
      const buffer = new ArrayBuffer(decoded.length);
      const bytes = new Uint8Array(buffer);
      for (let i = 0; i < bytes.length; i++) bytes[i] = decoded.charCodeAt(i);
      return buffer;
    }
    const response = await fetch(privateAssetUrl(`/_sharpite/binary/${message.data}`), { ...privateFetch, signal });
    if (!response.ok || response.headers.get('Content-Type') !== 'application/octet-stream') throw new Error('binary_unavailable');
    return response.arrayBuffer();
  }
  const receive = (text: unknown) => {
    const message = readHostMessage(text);
    if (!message || message.documentId !== documentId) return;
    const { kind, id, name } = message;
    if (kind === "reply") {
      const call = pending.get(id);
      if (call?.name === name) {
        if (call.binary) return;
        const complete = (settle: () => void) => {
          if (pending.get(id) !== call) return;
          pending.delete(id);
          call.clean();
          call.upload?.controller.abort();
          settle();
        };
        if ("error" in message) complete(() => call.reject(replyError(message)));
        else if ('binary' in message) {
          call.binary = new AbortController();
          readBinary(message, call.binary.signal).then(data => complete(() => call.resolve(data)),
            () => complete(() => call.reject(new Error('binary_unavailable'))));
        } else complete(() => call.resolve(message.data));
      } else {
        const stream = streams.get(id);
        if (stream?.name === name) stream.finish("error" in message ? replyError(message) : undefined);
      }
    } else if (kind === 'upload') {
      const call = pending.get(id) ?? streams.get(id);
      if (call?.name === name && call.upload) void sendBinary(message.data, call.upload);
    } else if (kind === 'stream-item') {
      const stream = streams.get(id);
      if (stream?.name === name) stream.item(message);
    } else if (kind === "event") {
      // Listeners registered while dispatching start with the next event.
      const listeners = subscriptions.get(name);
      if (!listeners) return;
      for (const [fn, registration] of [...listeners]) {
        if (listeners.get(fn) !== registration) continue;
        try { fn(message.data); } catch (e) { console.error(e); }
      }
    } else if (kind === "request") {
      const handler = requests.get(name);
      if (!handler) return post("failure", name, "no_handler", id);
      const respond = (kind: string, value: unknown) => {
        if (message.documentId === documentId && !serverDisconnected) post(kind, name, value, id);
      };
      Promise.resolve().then(() => handler(message.data))
        .then(value => respond("result", value))
        .catch(() => respond("failure", "handler_failed"));
    } else if (kind === "maximize-hover") windowControls?.hover(name === "enter");
    else if (kind === "window-controls") windowControls?.setEnabled(message.data);
    else if (kind === "razor") razor?.(message.data);
    else if (kind === "navigate") location.assign(message.data);
  };
  if (!SHARPITE_MESSAGE_PORT && !isServer) Object.defineProperty(globalThis, "__sharpiteReceive", { value: receive });
  // The host transport is scoped to the main-frame origin and receive checks the document ID.
  pipe.addEventListener?.("message", e => receive(e.data)); // sonda-ignore: js/postmessage-origin
  serverPipe?.onDisconnect(() => {
    serverDisconnected = true;
    for (const call of pending.values()) {
      call.clean();
      call.binary?.abort();
      call.upload?.controller.abort();
      call.reject(new Error('bridge_disconnected'));
    }
    pending.clear();
    for (const stream of streams.values()) stream.finish(new Error('bridge_disconnected'));
    for (const callbacks of subscriptions.values()) callbacks.clear();
    subscriptions.clear();
    fileDropTargets?.clear();
    requests.clear();
  });
  const on = (name: string, fn: Callback) => {
    let list = subscriptions.get(name);
    if (!list) {
      list = new Map();
      subscriptions.set(name, list);
      try { post("subscribe", name); }
      catch (error) { subscriptions.delete(name); throw error; }
    }
    const registration = list.get(fn) ?? Symbol();
    list.set(fn, registration);
    return () => {
      if (list.get(fn) !== registration) return;
      list.delete(fn);
      if (!list.size) {
        subscriptions.delete(name);
        post("unsubscribe", name);
      }
    };
  };
  function iterate(name: string, args: unknown[], rethrow?: (error: unknown) => never,
    binaryIndex?: number): AsyncIterableIterator<unknown, void> {
    const owner = documentId;
    const done = { done: true, value: undefined } as const;
    let id = 0;
    let sequence = 0;
    let read: StreamRead | undefined;
    let finished = false;
    let terminalError: Error | undefined;

    function consumeRead() {
      const current = read;
      read = undefined;
      if (current) clearTimeout(current.timer);
      return current;
    }

    const state: PendingStream = {
      name,
      item(message) {
        const current = read;
        if (message.sequence !== sequence || !current || current.binary) return;
        if ('binary' in message) {
          current.binary = new AbortController();
          readBinary(message, current.binary.signal).then(value => {
            if (read === current) consumeRead()?.resolve({ done: false, value });
          }, () => {
            if (read === current) cancel(new Error('binary_unavailable'));
          });
        } else consumeRead()?.resolve({ done: false, value: message.data });
      },
      finish(error) {
        if (finished) return;
        finished = true;
        streams.delete(id);
        state.upload?.controller.abort();
        const waiting = consumeRead();
        waiting?.binary?.abort();
        if (!waiting) terminalError = error;
        else if (error) waiting.reject(error);
        else waiting.resolve(done);
      }
    };

    function cancel(error?: Error) {
      const active = streams.get(id) === state;
      state.finish(error);
      if (active && owner === documentId) {
        try { post('cancel', name, null, id); }
        catch { /* The host still expires the stream when the transport is gone. */ }
      }
    }

    async function next() {
      if (terminalError) {
        const failure = terminalError;
        terminalError = undefined;
        throw failure;
      }
      if (finished) return done;
      if (owner !== documentId) {
        state.finish();
        throw new Error('document_replaced');
      }
      if (read) throw new Error('stream_busy');
      const first = id === 0;
      if (first) {
        if (callsFull()) throw new Error('too_many_calls');
        id = ++nextId;
        streams.set(id, state);
      }
      ++sequence;
      return new Promise<IteratorResult<unknown, void>>((resolve, reject) => {
        const longLived = name === 'desktop:webSocket.connect' || name === 'desktop:fs.watch' ||
          name === 'desktop:shell.execute' || name === 'desktop:shell.spawn';
        const timer = !first && longLived ? 0 : setTimeout(() => cancel(new Error('timeout')), 30000);
        read = { resolve, reject, timer };
        try {
          if (first) sendInvocation('stream', state, id, args, binaryIndex, () => cancel(new Error('binary_unavailable')));
          else post('stream-next', name, undefined, id, undefined, sequence);
        } catch (error) {
          cancel(error instanceof Error ? error : new Error('stream_send_failed', { cause: error }));
        }
      });
    }

    return {
      next: rethrow ? () => next().catch(rethrow) : next,
      async return() { cancel(); terminalError = undefined; return done; },
      [Symbol.asyncIterator]() { return this; }
    };
  }
  function invoke(name: string, args: unknown[], binaryIndex?: number, signal?: AbortSignal) {
    return new Promise((resolve, reject) => {
      if (signal?.aborted) return reject(new DOMException('The operation was aborted.', 'AbortError'));
      if (callsFull()) return reject(new Error("too_many_calls"));
      const id = ++nextId;
      const noDeadline = name.startsWith("desktop:dialogs.") || name === "desktop:webView.print" ||
        name === 'desktop:menus.popup' || name === 'desktop:updater.download' ||
        name === 'desktop:shortcuts.register' || name === 'desktop:shortcuts.registerMany' ||
        name === 'desktop:storage.clearAll';
      const cancel = (error: Error) => {
        if (pending.get(id) !== call) return;
        call.binary?.abort();
        call.upload?.controller.abort();
        call.clean();
        pending.delete(id);
        reject(error);
        try { post("cancel", name, null, id); }
        catch { /* The host still expires the call when the transport is gone. */ }
      };
      const abort = () => cancel(new DOMException('The operation was aborted.', 'AbortError'));
      const timer = noDeadline ? 0 : setTimeout(() => cancel(new Error("timeout")), 30000);
      const call: PendingCall = { name, resolve, reject, clean() {
        clearTimeout(timer);
        signal?.removeEventListener('abort', abort);
      } };
      pending.set(id, call);
      try {
        signal?.addEventListener('abort', abort, { once: true });
        // JSON.stringify converts skipped positions to null. Preserve explicit null separately.
        sendInvocation("invoke", call, id, args, binaryIndex, () => cancel(new Error('binary_unavailable')));
      }
      catch (error) {
        call.upload?.controller.abort();
        call.clean();
        pending.delete(id);
        reject(error);
      }
    });
  }
  Object.defineProperty(globalThis, "__sharpite", { value: Object.freeze({
    isBindingError(error: Error) { return bindingErrors.has(error); },
    stream: iterate,
    httpFetch(input: RequestInfo | URL, init?: HttpRequestOptions) {
      const limit = (SHARPITE_RAW_UPLOAD ? 16 : 0.5) * 1024 * 1024;
      return fetchThroughHost(input, init, limit, args => iterate('desktop:http.fetch', args, undefined, 1));
    },
    httpUploadFile(root: string, path: string, url: string | URL, options?: FileUploadOptions) {
      return uploadFileThroughHost(root, path, url, options, args => iterate('desktop:http.uploadFile', args));
    },
    httpDownloadFile(root: string, path: string, url: string | URL, options?: FileDownloadOptions) {
      return downloadFileThroughHost(root, path, url, options, args => iterate('desktop:http.downloadFile', args));
    },
    webSocketConnect(url: string | URL, options?: WebSocketOptions) {
      return connectThroughHost(url, options, args => iterate('desktop:webSocket.connect', args), invoke);
    },
    fileOpen(root: string, path: string, options: object = {}) {
      return openFileHandle(iterate('desktop:fs.open', [root, path, options]), invoke);
    },
    fileDropTarget(listener: (drop: FileDropTarget) => void) {
      fileDropTargets ??= createFileDropTargets(document, receive => on('desktop:files.dragChanged', receive));
      return fileDropTargets.listen(listener);
    },
    shellExecute(name: string, options?: ShellOptions) {
      return executeCommand(name, options, args => iterate('desktop:shell.execute', args));
    },
    shellSpawn(name: string, options?: ShellOptions) {
      return spawnCommand(name, options, args => iterate('desktop:shell.spawn', args), invoke);
    },
    clipboardReadImage() {
      return readClipboardImage(iterate('desktop:clipboard.readImage', []));
    },
    clipboardWriteImage(width: number, height: number, rgba: ArrayBuffer | ArrayBufferView) {
      return writeClipboardImage(width, height, rgba, invoke);
    },
    async imageFromBytes(data: ArrayBuffer | ArrayBufferView) {
      return readDecodedImage(iterate('desktop:image.fromBytes', [imageBytes(data)], undefined, 0));
    },
    imageFromFile(root: string, path: string) {
      return readDecodedImage(iterate('desktop:image.fromFile', [root, path]));
    },
    imageFromRgba,
    invoke,
    on,
    once(name: string, fn: Callback) {
      const off = on(name, data => {
        off();
        return fn(data);
      });
      return off;
    },
    handle(name: string, fn: Callback) {
      if (serverDisconnected) throw new Error('bridge_disconnected');
      if (requests.has(name)) throw new Error("duplicate_handler");
      requests.set(name, fn);
      return () => { if (requests.get(name) === fn) requests.delete(name); };
    }
  }) });
  if (SHARPITE_RAZOR && !isServer) {
    Object.defineProperty(window, "external", { configurable: true, value: {
      sendMessage: (value: string) => post("razor", "", value),
      receiveMessage: (fn: (value: string) => void) => { razor = fn; }
    } });
  }
  addEventListener('pagehide', () => fileDropTargets?.clear());
  addEventListener("pageshow", event => {
    if (!event.persisted) return;
    // History can restore the JS heap after the host has disposed its DI scope.
    // A cached Blazor renderer cannot reattach to a different component tree.
    if (SHARPITE_RAZOR || SHARPITE_MESSAGE_PORT || isServer) return location.reload();
    for (const call of pending.values()) {
      call.clean();
      call.binary?.abort();
      call.upload?.controller.abort();
      call.reject(new Error("document_replaced"));
    }
    pending.clear();
    for (const stream of streams.values()) stream.finish(new Error('document_replaced'));
    documentId = newDocumentId();
    post("hello", "");
    for (const name of subscriptions.keys()) post("subscribe", name);
  });
  post("hello", "");
})();
