import { desktop, sqlFinish, sqlPhase } from './sharpite/bindings.js';

const role = new URLSearchParams(location.search).get('role') ?? 'main';
const { sql } = desktop;
const note = { title: "Tails' workshop", score: '9007199254740993', details: null, content: 'AQID' };
const require = (condition, message) => { if (!condition) throw new Error(message); };

async function expectError(promise, message) {
  const result = await promise.then(() => 'success', error => error.message);
  require(result === message, `Expected ${message}, got ${result}`);
}

try {
  if (role === 'denied') {
    await expectError(sql.select('library', 'entries'), 'forbidden');
    await expectError(sql.execute('library', 'insert', note), 'forbidden');
  } else if (role === 'reader') {
    require(Array.isArray(await sql.select('library', 'entries')), 'missing reader rows');
    await expectError(sql.select('library', 'only-main'), 'forbidden');
    await expectError(sql.execute('library', 'insert', note), 'forbidden');
  } else {
    const phase = await sqlPhase();
    if (phase === 'base') {
      require((await sql.select('library', 'entries')).length === 0, 'new database was not empty');
      require(await sql.execute('library', 'insert', note) === 1, 'insert did not affect one row');
    } else {
      require((await sql.select('library', 'tag'))[0]?.tag === 'updated', 'second migration did not run');
    }
    const rows = await sql.select('library', 'entries');
    require(rows.length === 1 && rows[0].id === '1' && rows[0].title === note.title &&
            rows[0].score === note.score && rows[0].details === null && rows[0].content === note.content,
    'round-tripped SQLite row did not match');
    require((await sql.select('library', 'only-main'))[0]?.value === 'private result', 'main scope not present');
    await expectError(sql.select('missing', 'entries'), 'forbidden');
    await expectError(sql.select('library', 'missing'), 'forbidden');
    await expectError(sql.execute('library', 'entries'), 'forbidden');
    await expectError(sql.select('library', 'oversized'), 'database_limit');
    await expectError(sql.execute('library', 'insert', { ...note, score: 'not an integer' }), 'call_failed');
    await expectError(sql.execute('library', 'insert', { ...note, extra: true }), 'call_failed');
    const controller = new AbortController();
    controller.abort();
    const aborted = await sql.execute('library', 'insert', note, controller.signal).then(
      () => false, error => error.name === 'AbortError');
    require(aborted && (await sql.select('library', 'entries')).length === 1,
      'aborted or invalid executions changed the database');
  }
  await sqlFinish(role, null);
} catch (error) {
  await sqlFinish(role, String(error));
}
