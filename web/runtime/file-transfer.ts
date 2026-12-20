export type FileTransferProgress = {
  transferred: number;
  total: number | null;
  delta: number;
  bytesPerSecond: number;
  attempt: number;
};

interface FileTransferOptions {
  headers?: HeadersInit;
  redirect?: RequestRedirect;
  signal?: AbortSignal;
  onProgress?: (progress: FileTransferProgress) => void;
}

export type FileUploadOptions = FileTransferOptions & { method?: 'POST' | 'PUT' | 'PATCH' };
export type FileDownloadOptions = FileTransferOptions & { body?: string; replace?: boolean };
export type FileTransferResult = { status: number; url: string; bytes: number };
export type FileUploadResult = FileTransferResult & { responseText: string };

type OpenTransfer = (args: unknown[]) => AsyncIterableIterator<unknown, void>;
type TransferRequest = { method?: string; body?: string; replace?: boolean };
type HostResult = FileTransferResult & { charset: string | null };

export async function uploadFileThroughHost(root: string, path: string, url: string | URL,
  options: FileUploadOptions | undefined, open: OpenTransfer): Promise<FileUploadResult> {
  const { result, responseText } = await transfer(root, path, url, options, { method: options?.method }, true, open);
  return { ...result, responseText };
}

export async function downloadFileThroughHost(root: string, path: string, url: string | URL,
  options: FileDownloadOptions | undefined, open: OpenTransfer): Promise<FileTransferResult> {
  const { result } = await transfer(root, path, url, options, { body: options?.body, replace: options?.replace ?? true }, false, open);
  return result;
}

async function transfer(root: string, path: string, url: string | URL, options: FileTransferOptions | undefined,
  request: TransferRequest, upload: boolean, open: OpenTransfer) {
  const { signal, redirect = 'follow', onProgress } = options ?? {};
  signal?.throwIfAborted();
  const destination = new URL(url);
  destination.hash = '';
  const headers = new Headers(options?.headers);
  if (request.body !== undefined && !headers.has('content-type')) headers.set('content-type', 'text/plain;charset=UTF-8');
  const fields: [string, string][] = [];
  headers.forEach((value, name) => fields.push([name, value]));
  signal?.throwIfAborted();
  const stream = open([root, path, { ...request, url: destination.href, headers: fields, redirect }]);
  function cancel() { void stream.return?.().catch(() => undefined); }
  signal?.addEventListener('abort', cancel, { once: true });

  let result: FileTransferResult | undefined;
  let decoder: TextDecoder | undefined;
  const parts: string[] = [];
  try {
    for await (const frame of stream) {
      signal?.throwIfAborted();
      if (frame instanceof ArrayBuffer && decoder) {
        parts.push(decoder.decode(frame, { stream: true }));
      } else if (!result && isProgress(frame)) {
        onProgress?.(frame);
      } else if (!result && isResult(frame)) {
        result = { status: frame.status, url: frame.url, bytes: frame.bytes };
        if (upload) decoder = responseDecoder(frame.charset);
      } else throw new Error('invalid_transfer_response');
    }
    signal?.throwIfAborted();
    if (!result) throw new Error('missing_transfer_result');
    if (decoder) parts.push(decoder.decode());
    return { result, responseText: parts.join('') };
  } finally {
    signal?.removeEventListener('abort', cancel);
    cancel();
  }
}

function isProgress(value: unknown): value is FileTransferProgress {
  if (typeof value !== 'object' || value === null) return false;
  const part = value as Partial<FileTransferProgress>;
  return Number.isSafeInteger(part.transferred) && Number.isSafeInteger(part.delta) &&
    (part.total === null || Number.isSafeInteger(part.total)) && Number.isFinite(part.bytesPerSecond) &&
    Number.isSafeInteger(part.attempt);
}

function isResult(value: unknown): value is HostResult {
  if (typeof value !== 'object' || value === null) return false;
  const part = value as Partial<HostResult>;
  return typeof part.status === 'number' && part.status >= 200 && part.status < 300 &&
    typeof part.url === 'string' && Number.isSafeInteger(part.bytes) &&
    (part.charset === null || typeof part.charset === 'string');
}

function responseDecoder(charset: string | null) {
  try { return new TextDecoder(charset ?? undefined); }
  catch { return new TextDecoder(); }
}
