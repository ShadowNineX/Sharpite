interface HttpHead {
  status: number;
  statusText: string;
  url: string;
  headers: [string, string][];
  hasBody: boolean;
  redirected: boolean;
}

type OpenRequest = (args: unknown[]) => AsyncIterableIterator<unknown, void>;

export type HttpRequestOptions = RequestInit & { proxy?: string; timeoutMs?: number; connectTimeoutMs?: number; maxRedirections?: number };

export async function fetchThroughHost(input: RequestInfo | URL, init: HttpRequestOptions | undefined,
  uploadLimit: number, open: OpenRequest): Promise<Response> {
  if (init?.proxy !== undefined && (typeof init.proxy !== 'string' || !/^[a-z][a-z0-9_-]{0,31}$/.test(init.proxy)))
    throw new TypeError('Invalid HTTP proxy name');
  if (init?.timeoutMs !== undefined && (!Number.isInteger(init.timeoutMs) || init.timeoutMs < 1 || init.timeoutMs > 120_000))
    throw new RangeError('Invalid HTTP timeout');
  if (init?.connectTimeoutMs !== undefined && (!Number.isInteger(init.connectTimeoutMs) || init.connectTimeoutMs < 1 || init.connectTimeoutMs > 30_000))
    throw new RangeError('Invalid HTTP connect timeout');
  if (init?.maxRedirections !== undefined && (!Number.isInteger(init.maxRedirections) || init.maxRedirections < 0 || init.maxRedirections > 10))
    throw new RangeError('Invalid HTTP redirect limit');
  const request = new Request(input, init);
  const { signal } = request;
  const reason = () => signal.reason ?? new DOMException('The request was aborted.', 'AbortError');
  if (signal.aborted) throw reason();
  const body = await readBody(request, uploadLimit);
  if (signal.aborted) throw reason();

  const headers: [string, string][] = [];
  request.headers.forEach((value, name) => headers.push([name, value]));
  const url = new URL(request.url);
  url.hash = '';
  const iterator = open([{
    url: url.href, method: request.method, headers, hasBody: request.body !== null, redirect: request.redirect,
    ...(init?.proxy === undefined ? {} : { proxy: init.proxy }),
    ...(init?.timeoutMs === undefined ? {} : { timeoutMs: init.timeoutMs }),
    ...(init?.connectTimeoutMs === undefined ? {} : { connectTimeoutMs: init.connectTimeoutMs }),
    ...(init?.maxRedirections === undefined ? {} : { maxRedirections: init.maxRedirections }),
  }, body]);

  let controller: ReadableStreamDefaultController<Uint8Array<ArrayBuffer>> | undefined;
  let finished = false;
  const finish = () => {
    if (finished) return;
    finished = true;
    signal.removeEventListener('abort', abort);
    void iterator.return?.().catch(() => undefined);
  };
  const abort = () => {
    controller?.error(reason());
    finish();
  };
  signal.addEventListener('abort', abort, { once: true });

  try {
    const result = await iterator.next();
    if (signal.aborted) throw reason();
    if (result.done || !isHead(result.value)) throw new Error('invalid_http_response');
    const head = result.value;
    let responseBody: ReadableStream<Uint8Array<ArrayBuffer>> | null = null;
    if (head.hasBody) {
      responseBody = new ReadableStream<Uint8Array<ArrayBuffer>>({
        start(stream) { controller = stream; },
        async pull(stream) {
          try {
            const part = await iterator.next();
            if (finished) return;
            if (part.done) {
              stream.close();
              finish();
            } else if (part.value instanceof ArrayBuffer) stream.enqueue(new Uint8Array(part.value));
            else throw new Error('invalid_http_body');
          } catch (error) {
            if (!finished) stream.error(error);
            finish();
          }
        },
        cancel() { finish(); },
      }, { highWaterMark: 0 });
    } else finish();

    return withLocation(new Response(responseBody, head), head.url, head.redirected);
  } catch (error) {
    finish();
    throw error;
  }
}

async function readBody(request: Request, limit: number): Promise<Uint8Array<ArrayBuffer>> {
  if (!request.body) return new Uint8Array();
  const reader = request.body.getReader();
  const abort = () => { void reader.cancel(request.signal.reason).catch(() => undefined); };
  const parts: Uint8Array[] = [];
  let length = 0;
  request.signal.addEventListener('abort', abort, { once: true });
  try {
    while (true) {
      const { done, value } = await reader.read();
      if (done) break;
      length += value.byteLength;
      if (length > limit) throw new Error('binary_limit');
      parts.push(new Uint8Array(value));
    }
  } catch (error) {
    // Custom body sources may leave the cancellation promise pending.
    void reader.cancel(error).catch(() => undefined);
    throw error;
  } finally {
    request.signal.removeEventListener('abort', abort);
    reader.releaseLock();
  }
  const body = new Uint8Array(length);
  let offset = 0;
  for (const part of parts) {
    body.set(part, offset);
    offset += part.byteLength;
  }
  return body;
}

function isHead(value: unknown): value is HttpHead {
  if (typeof value !== 'object' || value === null) return false;
  const head = value as Partial<HttpHead>;
  return typeof head.status === 'number' && typeof head.statusText === 'string' && typeof head.url === 'string' &&
    Array.isArray(head.headers) && typeof head.hasBody === 'boolean' && typeof head.redirected === 'boolean';
}

function withLocation(response: Response, url: string, redirected: boolean): Response {
  return Object.defineProperties(response, {
    url: { value: url },
    redirected: { value: redirected },
    clone: { value(this: Response) { return withLocation(Response.prototype.clone.call(this), url, redirected); } },
  });
}
