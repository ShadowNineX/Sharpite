import { expect, it, vi } from 'vitest';
import { fetchThroughHost } from './http.ts';

const url = 'https://api.example.invalid/items';
const head = {
  status: 201,
  statusText: 'Created',
  url,
  headers: [['content-type', 'text/plain']],
  hasBody: true,
  redirected: true,
};

it('preserves fetch status, headers, location and streamed bytes', async () => {
  const open = vi.fn(async function* (_args: unknown[]) {
    yield head;
    yield new TextEncoder().encode('first ').buffer;
    yield new TextEncoder().encode('second').buffer;
  });
  const response = await fetchThroughHost(url, { method: 'POST', body: 'hello' }, 100, open);
  expect(open).toHaveBeenCalledWith([{
    url, method: 'POST', headers: [['content-type', 'text/plain;charset=UTF-8']], hasBody: true, redirect: 'follow',
  }, new TextEncoder().encode('hello')]);
  expect(response.status).toBe(201);
  expect(response.headers.get('content-type')).toBe('text/plain');
  expect(response.redirected).toBe(true);
  const duplicate = response.clone();
  expect(duplicate.url).toBe(url);
  expect(duplicate.redirected).toBe(true);
  expect(await response.text()).toBe('first second');
  expect(await duplicate.text()).toBe('first second');
});

it('limits the request body before starting a host invocation', async () => {
  const open = vi.fn();
  await expect(fetchThroughHost(url, { method: 'POST', body: new Uint8Array(33) }, 32, open))
    .rejects.toThrow('binary_limit');
  expect(open).not.toHaveBeenCalled();
});

it('forwards only bounded named proxy and timeout options', async () => {
  const open = vi.fn(async function* (_args: unknown[]) { yield { ...head, status: 204, hasBody: false }; });
  await fetchThroughHost(url, { proxy: 'work', timeoutMs: 120000, connectTimeoutMs: 30000, maxRedirections: 0 }, 100, open);
  expect(open).toHaveBeenCalledWith([expect.objectContaining({ proxy: 'work', timeoutMs: 120000, connectTimeoutMs: 30000, maxRedirections: 0 }), expect.any(Uint8Array)]);
  for (const options of [{ proxy: 'http://example.test' }, { proxy: '' }, { timeoutMs: 0 },
    { timeoutMs: 120001 }, { timeoutMs: NaN }, { connectTimeoutMs: 30001 }, { connectTimeoutMs: 1.5 },
    { maxRedirections: -1 }, { maxRedirections: 11 }, { maxRedirections: 0.5 }]) {
    await expect(fetchThroughHost(url, options, 100, open)).rejects.toThrow();
  }
  expect(open).toHaveBeenCalledTimes(1);
});

it('cancels the host iterator when the signal aborts after response headers', async () => {
  const controller = new AbortController();
  let release!: (value: IteratorResult<unknown, void>) => void;
  const iterator = {
    next: vi.fn().mockResolvedValueOnce({ done: false, value: head }).mockImplementationOnce(() =>
      new Promise<IteratorResult<unknown, void>>(resolve => { release = resolve; })),
    async return() {
      const end = { done: true, value: undefined } as const;
      release(end);
      return end;
    },
    [Symbol.asyncIterator]() { return this; },
  };
  const stop = vi.spyOn(iterator, 'return');
  const response = await fetchThroughHost(url, { signal: controller.signal }, 100, () => iterator);
  const reading = response.arrayBuffer();
  await vi.waitFor(() => expect(iterator.next).toHaveBeenCalledTimes(2));
  controller.abort();
  await expect(reading).rejects.toHaveProperty('name', 'AbortError');
  expect(stop).toHaveBeenCalledOnce();
});

it('returns a null body and releases the invocation for a HEAD response', async () => {
  const iterator = (async function* () { yield { ...head, status: 204, hasBody: false }; })();
  const stop = vi.spyOn(iterator, 'return');
  const response = await fetchThroughHost(url, { method: 'HEAD' }, 100, () => iterator);
  expect(response.body).toBeNull();
  expect(stop).toHaveBeenCalledOnce();
});
