import { spawn } from 'node:child_process';
import { resolve } from 'node:path';
import { createInterface } from 'node:readline';
import type { Readable, Writable } from 'node:stream';
import { automationTools } from './automation.ts';

type Arguments = Record<string, unknown>;
const windowName = { type: 'string', description: 'Local window name. Defaults to main.' };
const actions = ['show', 'hide', 'focus', 'minimize', 'maximize', 'restore', 'resize', 'move',
  'center', 'fullscreen', 'resizable', 'alwaysOnTop', 'decorations', 'title', 'zoom', 'back', 'forward',
  'devtools', 'reload', 'close'];
const integer = { type: 'integer' };
const empty = { type: 'object', properties: {}, additionalProperties: false };
const tools = [
  { name: 'app_info', description: 'Get the runtime and local window names.', inputSchema: empty },
  { name: 'windows_list', description: 'Read the state of local windows.', inputSchema: empty },
  {
    name: 'window_control', description: 'Change the state of a local native window.',
    inputSchema: { ...empty, required: ['action'], properties: {
      window: windowName, action: { type: 'string', enum: actions },
      width: integer, height: integer, x: integer, y: integer, percent: integer,
      enabled: { type: 'boolean' }, title: { type: 'string' },
    } },
  },
  ...automationTools.map(tool => ({
    ...tool, inputSchema: { ...tool.inputSchema, properties: { ...tool.inputSchema.properties, window: windowName } },
  })),
];

/** One local test app. Closing the driver also stops its child process. */
export interface AppDriver {
  call(name: string, args?: Arguments): Promise<unknown>;
  close(): Promise<void>;
}

/** Launch the apphost from a desktop Debug build with SharpiteAutomation enabled. */
export async function launchApp(executable: string, args: string[] = [], timeoutMs = 35_000): Promise<AppDriver> {
  if (!Number.isSafeInteger(timeoutMs) || timeoutMs < 1 || timeoutMs > 300_000) throw new RangeError('Invalid timeout.');
  const suffix = process.platform === 'win32' && !executable.toLowerCase().endsWith('.exe') ? '.exe' : '';
  const child = spawn(resolve(executable + suffix), args, {
    shell: false, windowsHide: true, stdio: ['pipe', 'pipe', 'inherit'],
    env: { ...process.env, SHARPITE_AUTOMATION_TRANSPORT: 'stdio' },
  });
  let closed = false;
  let sequence = 0;
  const waiting = new Map<number, (error?: Error, value?: unknown) => void>();
  const exited = new Promise<void>(done => child.once('close', () => done()));
  function finish(error: Error) {
    closed = true;
    for (const complete of waiting.values()) complete(error);
  }
  child.on('error', finish);
  child.stdin.on('error', finish);
  child.stdout.on('error', finish);
  child.once('exit', code => finish(new Error('Desktop app exited (' + code + ').')));
  const lines = createInterface({ input: child.stdout });
  lines.on('line', line => {
    const prefix = 'SHARPITE_AUTOMATION ';
    if (!line.startsWith(prefix)) return;
    try {
      const message = JSON.parse(line.slice(prefix.length));
      if (message.ready === true) waiting.get(0)?.();
      else waiting.get(message.id)?.(typeof message.error === 'string' ? new Error(message.error) : undefined, message.result);
    } catch { finish(new Error('Invalid response from the desktop app.')); }
  });
  function receive(id: number) {
    return new Promise<unknown>((accept, reject) => {
      const timer = setTimeout(() => {
        finish(new Error('Desktop automation timed out.'));
        child.kill();
      }, timeoutMs);
      waiting.set(id, (error, value) => {
        clearTimeout(timer);
        waiting.delete(id);
        if (error) reject(error);
        else accept(value);
      });
    });
  }
  async function close() {
    finish(new Error('Desktop automation closed.'));
    child.stdin.end();
    const timer = setTimeout(() => child.kill(), 5000);
    try { await exited; }
    finally { clearTimeout(timer); lines.close(); }
  }
  try { await receive(0); }
  catch (error) { await close(); throw error; }
  return {
    async call(command, parameters = {}) {
      if (closed) throw new Error('Desktop automation closed.');
      if (!tools.some(tool => tool.name === command)) throw new Error('Unknown automation tool.');
      if (waiting.size >= 32) throw new Error('Too many queued automation requests.');
      const id = ++sequence;
      const body = JSON.stringify({ id, command, arguments: parameters });
      if (body.length > 256 * 1024) throw new Error('Automation request is too large.');
      const reply = receive(id);
      child.stdin.write(body + '\n');
      return reply;
    },
    close,
  };
}

/** Serve only explicitly selected tools on MCP stdio until the client disconnects. */
export async function serveMcp(app: AppDriver, allowedTools: readonly string[],
  input: Readable = process.stdin, output: Writable = process.stdout): Promise<void> {
  const allowed = tools.filter(tool => allowedTools.includes(tool.name));
  const lines = createInterface({ input });
  let state: 'starting' | 'initializing' | 'ready' = 'starting';
  const send = (payload: object) => output.write(JSON.stringify({ jsonrpc: '2.0', ...payload }) + '\n');
  try {
    if (!allowed.length || allowed.length !== new Set(allowedTools).size) throw new Error('Specify known MCP tools.');
    for await (const line of lines) {
      if (line.length > 256 * 1024) { send({ id: null, error: { code: -32600, message: 'Request too large' } }); continue; }
      let request;
      try { request = JSON.parse(line); }
      catch { send({ id: null, error: { code: -32700, message: 'Parse error' } }); continue; }
      if (request?.jsonrpc !== '2.0' || typeof request.method !== 'string' ||
          ('id' in request && typeof request.id !== 'string' && !Number.isSafeInteger(request.id))) {
        send({ id: null, error: { code: -32600, message: 'Invalid Request' } });
        continue;
      }
      const { id, method, params } = request;
      if (id === undefined) {
        if (method === 'notifications/initialized' && state === 'initializing') state = 'ready';
        continue;
      }
      const fail = (code: number, message: string) => send({ id, error: { code, message } });
      if (method === 'initialize' && state === 'starting') {
        if (typeof params?.protocolVersion !== 'string') { fail(-32602, 'Missing protocol version'); continue; }
        state = 'initializing';
        send({ id, result: {
          protocolVersion: '2025-11-25', capabilities: { tools: {} },
          serverInfo: { name: 'sharpite-desktop', version: '1.0.0' },
        } });
      } else if (method === 'ping') send({ id, result: {} });
      else if (state !== 'ready') fail(-32002, 'Initialize the session first');
      else if (method === 'tools/list') send({ id, result: { tools: allowed } });
      else if (method === 'tools/call') {
        const args = params?.arguments ?? {};
        if (!allowed.some(tool => tool.name === params?.name) || typeof args !== 'object' || Array.isArray(args)) {
          fail(-32602, 'Invalid tool or arguments');
          continue;
        }
        try {
          const value = await app.call(params.name, args);
          send({ id, result: { content: [{ type: 'text', text: JSON.stringify(value ?? null) }] } });
        } catch (error) {
          const text = error instanceof Error ? error.message : 'Desktop tool failed';
          send({ id, result: { isError: true, content: [{ type: 'text', text }] } });
        }
      } else fail(-32601, 'Method not found');
    }
  } finally { lines.close(); await app.close(); }
}
