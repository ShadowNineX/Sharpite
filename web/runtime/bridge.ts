// Injected as a classic script. The host substitutes these constants for each window.
declare const SHARPITE_ALLOWED: boolean;
declare const SHARPITE_RAZOR: boolean;
declare const SHARPITE_TRACE: boolean;

interface HostPipe {
  postMessage(text: string): void;
  addEventListener?(event: "message", handler: (event: MessageEvent<string>) => void): void;
}
interface HostMessage {
  documentId: string;
  kind: "reply" | "request" | "event" | "navigate" | "razor";
  id: number;
  name: string;
  data: unknown;
  error?: string;
}
type Callback = (payload: unknown) => unknown;
interface PendingCall {
  resolve: (value: unknown) => void;
  reject: (error: Error) => void;
  timer: number;
}

(() => {
  "use strict";
  if (window !== window.top || !SHARPITE_ALLOWED) return;
  const secret = "%%secret%%";
  const native = window as Window & {
    chrome?: { webview?: HostPipe };
    webkit?: { messageHandlers: { sharpite: HostPipe } };
  };
  const pipe = native.chrome?.webview ?? native.webkit?.messageHandlers.sharpite;
  if (!pipe) return;
  const send = pipe.postMessage.bind(pipe);
  const documentId = Array.from(crypto.getRandomValues(new Uint32Array(4))).join("-");
  const pending = new Map<number, PendingCall>();
  const subscriptions = new Map<string, Set<Callback>>();
  const requests = new Map<string, Callback>();
  let nextId = 0;
  let razor: ((value: string) => void) | undefined;
  const post = (kind: string, name: string, data?: unknown, id = 0) =>
    send(JSON.stringify({ kind, name, data, id, documentId, secret }));
  if (SHARPITE_TRACE) {
    addEventListener("error", event => post("clientError", "", event.message));
    addEventListener("unhandledrejection", event => post("clientError", "", String(event.reason)));
  }
  const receive = (text: string) => {
    if (typeof text !== "string") return;
    const message: HostMessage = JSON.parse(text);
    if (message.documentId !== documentId) return;
    const { kind, id, name, data, error } = message;
    if (kind === "reply") {
      const call = pending.get(id);
      if (!call) return;
      pending.delete(id);
      clearTimeout(call.timer);
      if (error) call.reject(new Error(error));
      else call.resolve(data);
    } else if (kind === "event") {
      for (const fn of subscriptions.get(name) || []) {
        try { fn(data); } catch (e) { console.error(e); }
      }
    } else if (kind === "request") {
      const handler = requests.get(name);
      if (!handler) return post("failure", name, "no_handler", id);
      Promise.resolve().then(() => handler(data))
        .then(value => post("result", name, value, id))
        .catch(() => post("failure", name, "handler_failed", id));
    } else if (kind === "razor" && typeof data === "string") razor?.(data);
    else if (kind === "navigate" && typeof data === "string") location.assign(data);
  };
  Object.defineProperty(globalThis, "__sharpiteReceive", { value: receive });
  pipe.addEventListener?.("message", e => receive(e.data));
  Object.defineProperty(globalThis, "__sharpite", { value: Object.freeze({
    invoke(name: string, args: unknown[]) {
      return new Promise((resolve, reject) => {
        if (pending.size >= 256) return reject(new Error("too_many_calls"));
        const id = ++nextId;
        const timer = setTimeout(() => {
          pending.delete(id);
          reject(new Error("timeout"));
          post("cancel", name, null, id);
        }, 30000);
        pending.set(id, { resolve, reject, timer });
        try { post("invoke", name, args, id); }
        catch (error) { clearTimeout(timer); pending.delete(id); reject(error); }
      });
    },
    on(name: string, fn: Callback) {
      if (!subscriptions.has(name)) {
        subscriptions.set(name, new Set());
        post("subscribe", name);
      }
      const list = subscriptions.get(name)!;
      list.add(fn);
      return () => {
        if (list.delete(fn) && !list.size) {
          subscriptions.delete(name);
          post("unsubscribe", name);
        }
      };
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
  post("hello", "");
})();
