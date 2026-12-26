import { desktop, finish } from './sharpite/bindings.js';
const sql = desktop.sql;
let check = 'window grants';
try {
  if (location.search) {
    for (const name of ['postgres', 'mysql']) {
      const denied = await sql.select(name, 'rows').then(() => false, e => e.message === 'forbidden');
      if (!denied) throw Error('grant');
    }
  } else {
    const id = '9007199254740993';
    check = 'PostgreSQL insert and migrations';
    if (await sql.execute('postgres', 'insert', { id }) !== 1) throw Error('postgres insert');
    check = 'PostgreSQL count without ID';
    const pgResult = await sql.executeWithResult('postgres', 'no-op');
    if (pgResult.rowsAffected !== 0 || pgResult.lastInsertId !== null) throw Error('postgres ID availability');
    check = 'MySQL insert, migrations and ID';
    const result = await sql.executeWithResult('mysql', 'insert', { id });
    if (result.rowsAffected !== 1 || result.lastInsertId !== '1') throw Error('mysql insert ID');
    check = 'integer and default values';
    const pg = await sql.select('postgres', 'rows');
    const mysql = await sql.select('mysql', 'rows');
    if (pg[0].id !== id || mysql[0].large_value !== id || pg[0].marker !== 7 || mysql[0].marker !== 7) throw Error('rows');
    for (const name of ['postgres', 'mysql']) {
      check = name + ' journal and statement grants';
      const rows = await sql.select(name, 'journal');
      if (rows.length !== 2 || rows.some(row => row.dirty !== 0 && row.dirty !== false && row.dirty !== '0')) throw Error('journal');
      const denied = await sql.select(name, 'unregistered').then(() => false, e => e.message === 'forbidden');
      if (!denied) throw Error('statement grant');
    }
  }
  await finish(null);
} catch { await finish(check); }
