import { expect, it } from 'vitest';
import { readHostMessage } from './protocol.ts';

// Keep mutations reproducible on all JS engines without replacing global randomness.
function generator(seed: number) {
  let state = seed;
  return (limit: number) => {
    state ^= state << 13;
    state ^= state >>> 17;
    state ^= state << 5;
    return (state >>> 0) % limit;
  };
}

it.each([173, 6219])('rejects malformed wire messages with seed %i', seed => {
  const next = generator(seed);
  const fragments = ['simple', '🦊', 'Åland', '"', '\\', '\n', '\u0000', '\ud800'];
  const invalidIds = [null, 0, -1, 0.5, '1', true, Number.MAX_SAFE_INTEGER + 1];
  for (let index = 0; index < 128; index++) {
    const text = Array.from({ length: next(20) }, () => fragments[next(fragments.length)]).join('');
    const call = { documentId: 'page-' + text, name: 'read-' + text, id: Number.MAX_SAFE_INTEGER - index };
    const data = { type: 'ReadError', code: 'read', message: text, details: { paths: [text], retry: false } };
    const failure = { ...call, kind: 'reply', error: 'binding_error', data };
    const valid = [
      failure,
      { ...call, kind: 'reply', data: null },
      { ...call, kind: 'request', data: [text] },
      { ...call, kind: 'event', id: 0, data: false },
    ];
    const message = valid[next(valid.length)];
    const wire = JSON.stringify(message);
    const cut = next(wire.length);
    const label = `seed ${seed}, case ${index}`;
    expect(readHostMessage(wire.slice(0, cut)), label).toBeUndefined();
    expect(readHostMessage(wire.slice(0, cut) + '\0' + wire.slice(cut)), label).toBeUndefined();
    expect(readHostMessage(wire), label).toEqual(message);

    // Keep these mutations syntactically valid so they reach TypeBox.
    const missing: Partial<typeof data> = { ...data };
    const keys = ['type', 'code', 'message', 'details'] as const;
    delete missing[keys[next(keys.length)]];
    for (const invalid of [
      { ...failure, id: invalidIds[next(invalidIds.length)] },
      { ...failure, data: missing },
      { ...failure, data: { ...data, stack: text } },
      { ...failure, error: 'call_failed' },
      { ...message, extra: text },
    ]) {
      expect(readHostMessage(JSON.stringify(invalid)), label).toBeUndefined();
    }
    expect(readHostMessage(JSON.stringify(failure)), label).toEqual(failure);
  }
});
