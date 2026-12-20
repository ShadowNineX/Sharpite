using System.Data;
using System.Data.Common;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace Sharpite;

internal sealed class DatabaseMigrationException(string message) : InvalidOperationException(message);

internal static class DesktopDatabaseMigrations
{
    private const string Journal = "__sharpite_schema_migrations";
    private const int JournalFormat = 1;
    private const long PostgreSqlLock = 0x5348415250495445;

    private sealed record Step(int Version, string Sql, string Digest);

    internal static async Task ApplyAsync(DbConnection openConnection, string databaseName, DatabaseDialect dialect,
        IReadOnlyList<DatabaseMigration> migrations, CancellationToken token)
    {
        var plan = Plan(migrations);
        token.ThrowIfCancellationRequested();
        try
        {
            switch (dialect)
            {
                case DatabaseDialect.Sqlite:
                case DatabaseDialect.PostgreSql:
                    await ApplyTransactionalAsync(openConnection, databaseName, dialect, plan, token).ConfigureAwait(false);
                    break;
                case DatabaseDialect.MySql:
                    await ApplyMySqlAsync(openConnection, databaseName, plan, token).ConfigureAwait(false);
                    break;
                default:
                    throw new DatabaseMigrationException("Database migrations require SQLite, PostgreSQL, or MySQL.");
            }
        }
        catch (Exception) when (token.IsCancellationRequested)
        {
            throw new OperationCanceledException(token);
        }
        catch (DatabaseMigrationException) { throw; }
        catch (Exception)
        {
            // Providers can put submitted SQL, values and connection details in exceptions.
            throw new DatabaseMigrationException($"Could not apply migrations for database '{databaseName}'.");
        }
    }

    private static Step[] Plan(IReadOnlyList<DatabaseMigration> migrations)
    {
        var ordered = migrations.OrderBy(migration => migration.Version).ToArray();
        var result = new Step[ordered.Length];
        var previous = 0;
        for (var index = 0; index < ordered.Length; index++)
        {
            var migration = ordered[index];
            if (migration.Version <= previous || string.IsNullOrWhiteSpace(migration.Sql))
                throw new DatabaseMigrationException("Migrations need distinct positive versions and SQL text.");
            result[index] = new(migration.Version, migration.Sql, Digest(migration.Sql));
            previous = migration.Version;
        }
        return result;
    }

    private static async Task ApplyTransactionalAsync(DbConnection connection, string databaseName,
        DatabaseDialect dialect, Step[] plan, CancellationToken token)
    {
        var sqlite = dialect == DatabaseDialect.Sqlite;
        var isolation = sqlite ? IsolationLevel.Serializable : IsolationLevel.ReadCommitted;
        await using var transaction = await connection.BeginTransactionAsync(isolation, token).ConfigureAwait(false);
        try
        {
            var table = $"main.{Journal}";
            if (!sqlite)
            {
                // This lock is database-scoped. Read Committed takes a fresh snapshot after it is acquired.
                await ExecuteAsync(connection, transaction, "SELECT pg_catalog.pg_advisory_xact_lock(@lock_key)",
                    token, ("@lock_key", PostgreSqlLock)).ConfigureAwait(false);
                var schema = await ScalarAsync(connection, transaction, "SELECT pg_catalog.current_schema()", token)
                    .ConfigureAwait(false) as string;
                if (string.IsNullOrEmpty(schema) || schema == "pg_temp" ||
                    schema.StartsWith("pg_temp_", StringComparison.Ordinal))
                    throw new DatabaseMigrationException($"Database '{databaseName}' requires a persistent PostgreSQL schema.");
                table = $"\"{schema.Replace("\"", "\"\"", StringComparison.Ordinal)}\".{Journal}";
            }
            await CreateJournalAsync(connection, transaction, table, mysql: false, token).ConfigureAwait(false);
            if (sqlite)
            {
                // Take the writer lock before reading history even under a provider's deferred transaction.
                await ExecuteAsync(connection, transaction, $"UPDATE {table} SET dirty = dirty WHERE 0 = 1", token)
                    .ConfigureAwait(false);
            }
            var applied = await ReadHistoryAsync(connection, transaction, table, databaseName, plan, token).ConfigureAwait(false);
            for (var index = applied; index < plan.Length; index++)
            {
                var step = plan[index];
                await RunStepAsync(connection, transaction, databaseName, step, token).ConfigureAwait(false);
                await AddJournalEntryAsync(connection, transaction, table, step, dirty: false, token).ConfigureAwait(false);
            }
            token.ThrowIfCancellationRequested();
            await transaction.CommitAsync(CancellationToken.None).ConfigureAwait(false);
        }
        catch
        {
            try { await transaction.RollbackAsync(CancellationToken.None).ConfigureAwait(false); }
            catch { await CloseDuringCleanupAsync(connection).ConfigureAwait(false); }
            throw;
        }
    }

    private static async Task ApplyMySqlAsync(DbConnection connection, string databaseName, Step[] plan,
        CancellationToken token)
    {
        var schema = await ScalarAsync(connection, null, "SELECT DATABASE()", token).ConfigureAwait(false) as string;
        if (string.IsNullOrEmpty(schema))
            throw new DatabaseMigrationException($"Database '{databaseName}' requires a selected MySQL schema.");
        if (!IsOne(await ScalarAsync(connection, null, "SELECT @@session.autocommit", token).ConfigureAwait(false)))
            throw new DatabaseMigrationException($"Database '{databaseName}' requires MySQL autocommit for migrations.");

        var table = $"`{schema.Replace("`", "``", StringComparison.Ordinal)}`.{Journal}";
        // MySQL named locks are server-wide, unlike PostgreSQL advisory locks.
        var key = "sharpite.migration." + Digest(schema.ToUpperInvariant())[..40];
        var success = false;
        try
        {
            var acquired = await ScalarAsync(connection, null, "SELECT GET_LOCK(@lock_key, 30)", token,
                ("@lock_key", key)).ConfigureAwait(false);
            if (!IsOne(acquired))
                throw new DatabaseMigrationException($"Could not acquire the migration lock for database '{databaseName}'.");

            await CreateJournalAsync(connection, null, table, mysql: true, token).ConfigureAwait(false);
            var applied = await ReadHistoryAsync(connection, null, table, databaseName, plan, token).ConfigureAwait(false);
            for (var index = applied; index < plan.Length; index++)
            {
                var step = plan[index];
                token.ThrowIfCancellationRequested();
                await AddJournalEntryAsync(connection, null, table, step, dirty: true, token).ConfigureAwait(false);
                await RunStepAsync(connection, null, databaseName, step, token).ConfigureAwait(false);
                // Once the provider reports success, finish recording it even if the caller cancels concurrently.
                await CheckMySqlSessionAsync(connection, databaseName, schema, key).ConfigureAwait(false);
                var changed = await ExecuteAsync(connection, null,
                    $"UPDATE {table} SET dirty = 0 WHERE migration_version = @version AND sql_digest = @digest AND dirty = 1",
                    CancellationToken.None, ("@version", step.Version), ("@digest", step.Digest)).ConfigureAwait(false);
                if (changed != 1)
                    throw new DatabaseMigrationException($"The migration journal for database '{databaseName}' changed unexpectedly.");
            }
            success = true;
        }
        finally
        {
            if (connection.State == ConnectionState.Open)
            {
                try
                {
                    // A canceled GET_LOCK can have reached the server. Always release this session's lock.
                    await ScalarAsync(connection, null, "SELECT RELEASE_LOCK(@lock_key)", CancellationToken.None,
                        ("@lock_key", key)).ConfigureAwait(false);
                }
                catch
                {
                    await CloseDuringCleanupAsync(connection).ConfigureAwait(false);
                    if (success) throw new DatabaseMigrationException($"Could not release the migration lock for database '{databaseName}'.");
                }
            }
        }
        token.ThrowIfCancellationRequested();
    }

    private static async Task CheckMySqlSessionAsync(DbConnection connection, string databaseName, string schema, string key)
    {
        await using var command = CreateCommand(connection, null,
            "SELECT DATABASE(), @@session.autocommit, IS_USED_LOCK(@lock_key) = CONNECTION_ID()", [("@lock_key", key)]);
        await using var reader = await command.ExecuteReaderAsync(CancellationToken.None).ConfigureAwait(false);
        if (!await reader.ReadAsync(CancellationToken.None).ConfigureAwait(false) ||
            !string.Equals(reader.GetValue(0) as string, schema, StringComparison.Ordinal) ||
            !IsOne(reader.GetValue(1)) || !IsOne(reader.GetValue(2)))
            throw new DatabaseMigrationException($"A MySQL migration for database '{databaseName}' changed its session settings or lock.");
    }

    private static Task<int> CreateJournalAsync(DbConnection connection, DbTransaction? transaction,
        string table, bool mysql, CancellationToken token) =>
        ExecuteAsync(connection, transaction, $"""
            CREATE TABLE IF NOT EXISTS {table} (
                migration_version INTEGER NOT NULL PRIMARY KEY CHECK (migration_version > 0),
                journal_format INTEGER NOT NULL CHECK (journal_format = {JournalFormat}),
                sql_digest VARCHAR(64) NOT NULL,
                dirty INTEGER NOT NULL CHECK (dirty IN (0, 1))
            ){(mysql ? " ENGINE=InnoDB" : "")}
            """, token);

    private static async Task<int> ReadHistoryAsync(DbConnection connection, DbTransaction? transaction,
        string table, string databaseName, Step[] plan, CancellationToken token)
    {
        await using var command = CreateCommand(connection, transaction,
            $"SELECT migration_version, journal_format, sql_digest, dirty FROM {table} ORDER BY migration_version", []);
        await using var reader = await command.ExecuteReaderAsync(token).ConfigureAwait(false);
        var applied = 0;
        while (await reader.ReadAsync(token).ConfigureAwait(false))
        {
            var version = reader.GetInt32(0);
            if (reader.GetInt32(1) != JournalFormat)
                throw new DatabaseMigrationException($"Database '{databaseName}' has an unsupported migration journal format.");
            if (reader.GetInt32(3) != 0)
                throw new DatabaseMigrationException($"Database '{databaseName}' has unfinished migration {version}. Reconcile the schema and journal before retrying.");
            if (applied >= plan.Length || version != plan[applied].Version ||
                !string.Equals(reader.GetString(2), plan[applied].Digest, StringComparison.Ordinal))
                throw new DatabaseMigrationException($"The migration history for database '{databaseName}' does not match the configured migrations at version {version}.");
            applied++;
        }
        return applied;
    }

    private static async Task RunStepAsync(DbConnection connection, DbTransaction? transaction,
        string databaseName, Step step, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        try { await ExecuteAsync(connection, transaction, step.Sql, token).ConfigureAwait(false); }
        catch (Exception)
        {
            token.ThrowIfCancellationRequested();
            var recovery = transaction is null ? " Reconcile the schema and dirty journal before retrying." : "";
            throw new DatabaseMigrationException($"Migration {step.Version} for database '{databaseName}' failed.{recovery}");
        }
    }

    private static Task<int> AddJournalEntryAsync(DbConnection connection, DbTransaction? transaction,
        string table, Step step, bool dirty, CancellationToken token) =>
        ExecuteAsync(connection, transaction, $"""
            INSERT INTO {table} (migration_version, journal_format, sql_digest, dirty)
            VALUES (@version, @format, @digest, @dirty)
            """, token, ("@version", step.Version), ("@format", JournalFormat), ("@digest", step.Digest),
            ("@dirty", dirty ? 1 : 0));

    private static async Task<int> ExecuteAsync(DbConnection connection, DbTransaction? transaction,
        string sql, CancellationToken token, params (string Name, object Value)[] parameters)
    {
        await using var command = CreateCommand(connection, transaction, sql, parameters);
        return await command.ExecuteNonQueryAsync(token).ConfigureAwait(false);
    }

    private static async Task<object?> ScalarAsync(DbConnection connection, DbTransaction? transaction,
        string sql, CancellationToken token, params (string Name, object Value)[] parameters)
    {
        await using var command = CreateCommand(connection, transaction, sql, parameters);
        return await command.ExecuteScalarAsync(token).ConfigureAwait(false);
    }

    private static DbCommand CreateCommand(DbConnection connection, DbTransaction? transaction, string sql,
        (string Name, object Value)[] parameters)
    {
        var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = sql;
        foreach (var (name, value) in parameters)
        {
            var parameter = command.CreateParameter();
            parameter.ParameterName = name;
            parameter.Value = value;
            command.Parameters.Add(parameter);
        }
        return command;
    }

    private static bool IsOne(object? value) =>
        value is not (null or DBNull) && Convert.ToInt32(value, CultureInfo.InvariantCulture) == 1;

    private static string Digest(string value) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(value)));

    private static async Task CloseDuringCleanupAsync(DbConnection connection)
    {
        try { await connection.CloseAsync().ConfigureAwait(false); }
        catch { }
    }
}
