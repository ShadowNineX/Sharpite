import { expect, it, vi } from 'vitest';
import { executeCommand } from './shell.js';

it('preserves the default wire and sends only the selected profile name', async () => {
  const open = vi.fn(async function* (_args: unknown[]) {
    yield { id: null, pid: 123 };
    yield { exitCode: 0 };
  });
  await executeCommand('worker', { args: ['one'] }, open);
  expect(open).toHaveBeenLastCalledWith(['worker', ['one']]);
  await executeCommand('worker', { args: ['two'], profile: 'safe' }, open);
  expect(open).toHaveBeenLastCalledWith(['worker', { args: ['two'], profile: 'safe' }]);
  await expect(executeCommand('worker', { profile: '../bad' }, open)).rejects.toThrow('Invalid command profile');
  expect(open).toHaveBeenCalledTimes(2);
});
