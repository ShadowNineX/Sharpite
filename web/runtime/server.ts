/** A main-frame browser transport. The server authenticates the WebSocket handshake. */
export interface ServerPipe {
  postMessage(text: string): void;
  addEventListener(event: 'message', handler: (event: MessageEvent<string>) => void): void;
  onDisconnect(handler: () => void): void;
}

export function createServerPipe(
  location: Pick<Location, 'protocol' | 'host'>,
  Socket: typeof WebSocket,
  lifecycle: Pick<Window, 'addEventListener' | 'removeEventListener'>,
): ServerPipe {
  if ((location.protocol !== 'http:' && location.protocol !== 'https:') || !location.host)
    throw new Error('bridge_origin_unavailable');
  const protocol = location.protocol === 'https:' ? 'wss:' : 'ws:';
  const origin = `${protocol}//${location.host}`;
  const socket = new Socket(`${origin}/_sharpite/socket`);
  const encoder = new TextEncoder();
  const queue: string[] = [];
  let queuedBytes = 0;
  let closed = false;
  let receive: ((event: MessageEvent<string>) => void) | undefined;
  let disconnected: (() => void) | undefined;
  const stop = () => {
    if (closed) return;
    closed = true;
    queue.length = 0;
    queuedBytes = 0;
    lifecycle.removeEventListener('pagehide', pagehide);
    receive = undefined;
    const handler = disconnected;
    disconnected = undefined;
    handler?.();
  };
  const pagehide = () => {
    stop();
    socket.close();
  };
  lifecycle.addEventListener('pagehide', pagehide, { once: true });
  socket.addEventListener('open', () => {
    if (closed) return;
    try {
      for (const text of queue) socket.send(text);
      queue.length = 0;
      queuedBytes = 0;
    } catch {
      stop();
      socket.close();
    }
  });
  socket.addEventListener('message', event => {
    if (!closed && event.origin === origin && typeof event.data === 'string') receive?.(event as MessageEvent<string>);
  });
  socket.addEventListener('close', stop);
  socket.addEventListener('error', () => { stop(); socket.close(); });
  return {
    postMessage(text) {
      if (text.length > 2_000_000) throw new Error('message_too_large');
      const bytes = encoder.encode(text).byteLength;
      if (bytes > 2_000_000) throw new Error('message_too_large');
      if (socket.readyState > 1) stop();
      if (closed) throw new Error('bridge_disconnected');
      if (socket.readyState === 1) {
        if (socket.bufferedAmount + bytes > 4_000_000) throw new Error('bridge_queue_full');
        try { socket.send(text); }
        catch (error) { stop(); socket.close(); throw error; }
        return;
      }
      if (queue.length >= 512 || queuedBytes + bytes > 4_000_000) throw new Error('bridge_queue_full');
      queue.push(text);
      queuedBytes += bytes;
    },
    addEventListener(_event, handler) { receive = handler; },
    onDisconnect(handler) { if (closed) handler(); else disconnected = handler; },
  };
}
