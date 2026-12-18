import { readHostMessage } from './protocol';
import { installWindowControls } from './window';

// Bundled as a classic script. The host substitutes these constants for each window.
declare const SHARPITE_ALLOWED: boolean;
declare const SHARPITE_RAZOR: boolean;
declare const SHARPITE_TRACE: boolean;
declare const SHARPITE_BORDERLESS: boolean;

interface HostPipe {
  postMessage(text: string): void;
  addEventListener?(event: "message", handler: (event: MessageEvent<string>) => void): void;
}
type Callback = (payload: unknown) => unknown;
interface PendingCall {
  name: string;
  resolve: (value: unknown) => void;
  reject: (error: Error) => void;
  timer: number;
}

(() => {
  "use strict";
  if (window !== window.top || !SHARPITE_ALLOWED) return;
  const secret = "%%secret%%";
  const native = window as Window & {
    __sharpitePost?: (text: string) => void;
    navigation?: EventTarget;
    chrome?: { webview?: HostPipe };
    webkit?: { messageHandlers: { sharpite: HostPipe } };
  };
  // Chromium can commit about:blank without a network request. Preserve the
  // current page and pending calls when it tries to navigate to a special URL.
  if (native.__sharpitePost) native.navigation?.addEventListener("navigate", event => {
    const { destination } = event as Event & { destination: { url: string } };
    if (!/^https?:/i.test(destination.url)) event.preventDefault();
  });
  const pipe: HostPipe | undefined = native.__sharpitePost ? { postMessage: native.__sharpitePost }
    : native.chrome?.webview ?? native.webkit?.messageHandlers.sharpite;
  if (!pipe) return;
  const send = pipe.postMessage.bind(pipe);
  const newDocumentId = () => Array.from(crypto.getRandomValues(new Uint32Array(4))).join("-");
  let documentId = newDocumentId();
  const pending = new Map<number, PendingCall>();
  const bindingErrors = new WeakSet<Error>();
  const subscriptions = new Map<string, Map<Callback, symbol>>();
  const requests = new Map<string, Callback>();
  let nextId = 0;
  let razor: ((value: string) => void) | undefined;
  const post = (kind: string, name: string, data?: unknown, id = 0, omitted?: string) =>
    send(JSON.stringify({ kind, name, data, id, documentId, secret, omitted }));
  const hover = SHARPITE_BORDERLESS ? installWindowControls(post, Boolean(native.chrome?.webview || (native.__sharpitePost && navigator.platform.startsWith('Win')))) : undefined;
  if (SHARPITE_TRACE) {
    const report = (message: string) => post("clientError", "", message.slice(0, 2048));
    addEventListener("error", event => {
      const file = event.filename?.split(/[?#]/, 1)[0]?.split("/").pop();
      report(file ? `${file}(${event.lineno},${event.colno}): ${event.message}` : event.message);
    });
    addEventListener("unhandledrejection", event => report(`Unhandled rejection: ${String(event.reason)}`));
  }
  const receive = (text: unknown) => {
    const message = readHostMessage(text);
    if (!message || message.documentId !== documentId) return;
    const { kind, id, name } = message;
    if (kind === "reply") {
      const call = pending.get(id);
      if (!call || call.name !== name) return;
      pending.delete(id);
      clearTimeout(call.timer);
      if ("error" in message && "data" in message) {
        const { type, code, message: description, details } = message.data;
        const failure = Object.assign(new Error(description), { name: type, code, details });
        bindingErrors.add(failure);
        call.reject(failure);
      } else if ("error" in message) call.reject(new Error(message.error));
      else call.resolve(message.data);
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
        if (message.documentId === documentId) post(kind, name, value, id);
      };
      Promise.resolve().then(() => handler(message.data))
        .then(value => respond("result", value))
        .catch(() => respond("failure", "handler_failed"));
    } else if (kind === "maximize-hover") hover?.(name === "enter");
    else if (kind === "razor") razor?.(message.data);
    else if (kind === "navigate") location.assign(message.data);
  };
  Object.defineProperty(globalThis, "__sharpiteReceive", { value: receive });
  // This is the WebView2 host channel, never window.postMessage. The native
  // host validates the main-frame origin and receive checks the document ID.
  pipe.addEventListener?.("message", e => receive(e.data)); // sonda-ignore: js/postmessage-origin
  const on = (name: string, fn: Callback) => {
    let list = subscriptions.get(name);
    if (!list) {
      list = new Map();
      subscriptions.set(name, list);
      post("subscribe", name);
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
  Object.defineProperty(globalThis, "__sharpite", { value: Object.freeze({
    isBindingError(error: Error) { return bindingErrors.has(error); },
    invoke(name: string, args: unknown[]) {
      return new Promise((resolve, reject) => {
        if (pending.size >= 256) return reject(new Error("too_many_calls"));
        const id = ++nextId;
        const modal = name.startsWith("desktop:dialogs.") || name === "desktop:webView.print" || name === "desktop:menus.popup";
        const timer = modal ? 0 : setTimeout(() => {
          pending.delete(id);
          reject(new Error("timeout"));
          post("cancel", name, null, id);
        }, 30000);
        pending.set(id, { name, resolve, reject, timer });
        try {
          // JSON.stringify converts skipped positions to null. Preserve explicit null separately.
          const omitted = args.includes(undefined) ? args.map(value => value === undefined ? '1' : '0').join('') : undefined;
          post("invoke", name, args, id, omitted);
        }
        catch (error) { clearTimeout(timer); pending.delete(id); reject(error); }
      });
    },
    on,
    once(name: string, fn: Callback) {
      const off = on(name, data => {
        off();
        return fn(data);
      });
      return off;
    },
    handle(name: string, fn: Callback) {
      if (requests.has(name)) throw new Error("duplicate_handler");
      requests.set(name, fn);
      return () => { if (requests.get(name) === fn) requests.delete(name); };
    }
  }) });
  if (SHARPITE_RAZOR) {
    Object.defineProperty(window, "external", { configurable: true, value: {
      sendMessage: (value: string) => post("razor", "", value),
      receiveMessage: (fn: (value: string) => void) => { razor = fn; }
    } });
  }
  addEventListener("pageshow", event => {
    if (!event.persisted) return;
    // History can restore the JS heap after the host has disposed its DI scope.
    // A cached Blazor renderer cannot reattach to a different component tree.
    if (SHARPITE_RAZOR) return location.reload();
    for (const call of pending.values()) {
      clearTimeout(call.timer);
      call.reject(new Error("document_replaced"));
    }
    pending.clear();
    documentId = newDocumentId();
    post("hello", "");
    for (const name of subscriptions.keys()) post("subscribe", name);
  });
  post("hello", "");
})();
