# Database execute results

`desktop.sql.execute()` continues to return the provider's affected-row count. Use `executeWithResult()` when a registered execute statement needs both the count and an insert ID:

```ts
const result = await desktop.sql.executeWithResult('library', 'add-note', { title: 'First note' });
console.log(result.rowsAffected, result.lastInsertId);
```

`lastInsertId` is a decimal string, preserving integers outside JavaScript's safe numeric range. It is `null` when the app has not registered an ID reader for the statement or the reader returns null. The operation has the same database and statement grants as `execute()`. It does not expose arbitrary SQL to the page.

The app must explicitly register an ID reader that is appropriate for its provider and statement. The reader receives the command that just executed, with its connection still open; Sharpite does not issue an extra query or guess an ID. For example, with Microsoft.Data.Sqlite and its existing SQLitePCL dependency:

```csharp
database.ExecuteWithLastInsertId("add-note",
    "INSERT INTO notes(title) VALUES (@title)",
    (command, cancellationToken) =>
    {
        cancellationToken.ThrowIfCancellationRequested();
        var connection = (Microsoft.Data.Sqlite.SqliteConnection)command.Connection!;
        return ValueTask.FromResult<object?>(SQLitePCL.raw.sqlite3_last_insert_rowid(connection.Handle!));
    },
    new DatabaseParameter("title", DbType.String));
```

The callback must return an integer or null and must not dispose the command or connection. It runs only for `executeWithResult()`, after the execute succeeds. Provider errors are sanitized, and cancellation is passed to the reader. A write may already have committed if the reader fails or cancellation arrives; retry with care. Providers without a suitable ID may use a separately registered statement with their own `RETURNING` support instead.
