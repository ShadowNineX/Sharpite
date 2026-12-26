using System.Buffers;
using System.Data;
using System.Data.Common;
using System.Globalization;
using System.Numerics;
using System.Text.Json;

namespace Sharpite;

/// <summary>Controls which registered database operations a document can call.</summary>
[Flags]
public enum DatabaseAccess
{
    /// <summary>Grants no database operations.</summary>
    None = 0,
    /// <summary>Grants statements registered as select operations.</summary>
    Select = 1,
    /// <summary>Grants statements registered as execute operations.</summary>
    Execute = 2
}

/// <summary>Identifies the database engine used for migrations.</summary>
public enum DatabaseDialect
{
    /// <summary>Runs without managed migrations.</summary>
    None,
    /// <summary>Uses the SQLite migration dialect.</summary>
    Sqlite,
    /// <summary>Uses the PostgreSQL migration dialect.</summary>
    PostgreSql,
    /// <summary>Uses the MySQL migration dialect.</summary>
    MySql
}

/// <summary>Declares a typed SQL input parameter supplied by a caller.</summary>
/// <param name="Name">The case-sensitive JSON key and SQL parameter name without the @ prefix.</param>
/// <param name="Type">The ADO.NET scalar type passed to the provider.</param>
/// <param name="AllowNull">Whether the named JSON value may be null. The key is always required.</param>
public sealed record DatabaseParameter(string Name, DbType Type, bool AllowNull = false);

/// <summary>Declares the application-owned SQL statements and migrations for a named database.</summary>
public sealed class DatabaseOptions
{
    private readonly Dictionary<string, DatabaseStatement> statements = new(StringComparer.Ordinal);
    private readonly List<DatabaseMigration> migrations = [];
    private DatabaseDialect dialect;

    /// <summary>Registers a named statement whose result is a list of rows.</summary>
    /// <param name="name">A unique statement name of up to 64 lowercase ASCII letters, digits or hyphens, beginning with a letter or digit.</param>
    /// <param name="sql">App-owned SQL text using named @parameter placeholders.</param>
    /// <param name="parameters">The input parameters supplied as named JSON values.</param>
    /// <returns>These options.</returns>
    /// <remarks>The app assigns this operation to the select grant. Use a statement appropriate for that grant.</remarks>
    public DatabaseOptions Select(string name, string sql, params DatabaseParameter[] parameters) =>
        AddStatement(name, sql, DatabaseAccess.Select, parameters);

    /// <summary>Registers a named statement whose result is the provider's affected-row count.</summary>
    /// <param name="name">A unique statement name of up to 64 lowercase ASCII letters, digits or hyphens, beginning with a letter or digit.</param>
    /// <param name="sql">App-owned SQL text using named @parameter placeholders.</param>
    /// <param name="parameters">The input parameters supplied as named JSON values.</param>
    /// <returns>These options.</returns>
    public DatabaseOptions Execute(string name, string sql, params DatabaseParameter[] parameters) =>
        AddStatement(name, sql, DatabaseAccess.Execute, parameters);

    /// <summary>Registers an execute statement with an application-supplied provider insert ID reader.</summary>
    /// <param name="name">A unique statement name.</param>
    /// <param name="sql">App-owned SQL text using named @parameter placeholders.</param>
    /// <param name="readLastInsertId">Reads an integer ID or null from the executed command and its open connection.</param>
    /// <param name="parameters">The input parameters supplied as named JSON values.</param>
    /// <returns>These options.</returns>
    /// <remarks>The callback runs only for executeWithResult after a successful execute. It must not dispose the command or connection.
    /// The write may already have committed if the callback fails or cancellation occurs.</remarks>
    public DatabaseOptions ExecuteWithLastInsertId(string name, string sql,
        Func<DbCommand, CancellationToken, ValueTask<object?>> readLastInsertId, params DatabaseParameter[] parameters)
    {
        ArgumentNullException.ThrowIfNull(readLastInsertId);
        return AddStatement(name, sql, DatabaseAccess.Execute, parameters, readLastInsertId);
    }

    /// <summary>Selects the dialect used by the migration runner.</summary>
    /// <param name="dialect">The dialect of the database opened by the connection factory.</param>
    /// <returns>These options.</returns>
    public DatabaseOptions UseMigrationDialect(DatabaseDialect dialect)
    {
        if (!Enum.IsDefined(dialect)) throw new ArgumentOutOfRangeException(nameof(dialect));
        this.dialect = dialect;
        return this;
    }

    /// <summary>Registers an app-owned SQL migration to run before statements in this database.</summary>
    /// <param name="version">A unique positive version. Migrations run in ascending version order.</param>
    /// <param name="sql">The SQL for this migration.</param>
    /// <returns>These options.</returns>
    public DatabaseOptions AddMigration(int version, string sql)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(version);
        ArgumentException.ThrowIfNullOrWhiteSpace(sql);
        if (migrations.Any(item => item.Version == version))
            throw new ArgumentException("Database migration versions must be unique.", nameof(version));
        migrations.Add(new(version, sql));
        return this;
    }

    internal static void ValidateName(string name)
    {
        ArgumentException.ThrowIfNullOrEmpty(name);
        if (name.Length > 64 || name[0] == '-' || name.Any(ch => ch is not (>= 'a' and <= 'z' or >= '0' and <= '9' or '-')))
            throw new ArgumentException("Use a database or statement name of up to 64 lowercase ASCII letters, digits or hyphens, beginning with a letter or digit.", nameof(name));
    }

    internal DesktopDatabase Create(string name, Func<DbConnection> createConnection)
    {
        if (migrations.Count > 0 && dialect == DatabaseDialect.None)
            throw new InvalidOperationException("Select a migration dialect before registering a database with migrations.");
        return new(name, createConnection, new(statements, StringComparer.Ordinal), dialect, [.. migrations.OrderBy(item => item.Version)]);
    }

    private DatabaseOptions AddStatement(string name, string sql, DatabaseAccess access, DatabaseParameter[] parameters,
        Func<DbCommand, CancellationToken, ValueTask<object?>>? readLastInsertId = null)
    {
        ValidateName(name);
        ArgumentException.ThrowIfNullOrWhiteSpace(sql);
        ArgumentNullException.ThrowIfNull(parameters);
        if (parameters.Length > 64) throw new ArgumentException("A database statement can bind at most 64 parameters.", nameof(parameters));

        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var parameter in parameters)
        {
            if (parameter?.Name is not { Length: > 0 and <= 64 } key ||
                (!char.IsAsciiLetter(key[0]) && key[0] != '_') ||
                key.Any(ch => !char.IsAsciiLetterOrDigit(ch) && ch != '_') || !names.Add(key))
                throw new ArgumentException("Use unique SQL parameter names of up to 64 ASCII letters, digits or underscores, beginning with a letter or underscore.", nameof(parameters));
            if (!Enum.IsDefined(parameter.Type) || parameter.Type == DbType.Object)
                throw new ArgumentException("Use a supported scalar database parameter type.", nameof(parameters));
        }

        if (!statements.TryAdd(name, new(access, sql, [.. parameters], readLastInsertId)))
            throw new ArgumentException("Database statement names must be unique.", nameof(name));
        return this;
    }
}

public sealed partial class SharpiteBuilder
{
    internal readonly Dictionary<string, DesktopDatabase> Databases = new(StringComparer.Ordinal);

    /// <summary>Registers a named database whose statements can be granted to a local document.</summary>
    /// <param name="name">A unique name of up to 64 lowercase ASCII letters, digits or hyphens, beginning with a letter or digit.</param>
    /// <param name="createConnection">Creates a fresh closed connection using application configuration. Sharpite disposes each connection after use.</param>
    /// <param name="configure">Declares the SQL statements and migrations.</param>
    /// <returns>This builder.</returns>
    public SharpiteBuilder AddDatabase(string name, Func<DbConnection> createConnection, Action<DatabaseOptions> configure)
    {
        DatabaseOptions.ValidateName(name);
        ArgumentNullException.ThrowIfNull(createConnection);
        ArgumentNullException.ThrowIfNull(configure);
        var options = new DatabaseOptions();
        configure(options);
        if (!Databases.TryAdd(name, options.Create(name, createConnection)))
            throw new ArgumentException("Database names must be unique.", nameof(name));
        return this;
    }
}

internal sealed record DatabaseStatement(DatabaseAccess Access, string Sql, DatabaseParameter[] Parameters,
    Func<DbCommand, CancellationToken, ValueTask<object?>>? ReadLastInsertId = null);

internal sealed record DatabaseMigration(int Version, string Sql);

internal sealed class DatabaseLimitException() : Exception("The database input or result exceeds a bridge limit.");

internal sealed class DesktopDatabase(string name, Func<DbConnection> createConnection,
    Dictionary<string, DatabaseStatement> statements, DatabaseDialect dialect, DatabaseMigration[] migrations)
{
    private const int MaximumJsonBytes = 256 * 1024;
    private const int MaximumRows = 1024;
    private const int MaximumColumns = 128;
    private const long MaximumSafeInteger = 9_007_199_254_740_991L;
    private static readonly string[] TimeFormats = ["HH:mm:ss", "HH:mm:ss.FFFFFFF"];
    private readonly SemaphoreSlim migrationGate = new(1, 1);
    private bool initialized = dialect == DatabaseDialect.None;

    internal bool Contains(string statement, DatabaseAccess access) =>
        statements.TryGetValue(statement, out var item) && item.Access == access;

    internal async Task<JsonElement> RunAsync(string statement, DatabaseAccess access, JsonElement values, CancellationToken token,
        bool includeResult = false)
    {
        token.ThrowIfCancellationRequested();
        if (!statements.TryGetValue(statement, out var operation) || operation.Access != access)
            throw new InvalidOperationException("The database statement is unavailable for this operation.");
        var bound = ReadArguments(operation.Parameters, values);

        try
        {
            await EnsureInitializedAsync(token).ConfigureAwait(false);
            await using var connection = await OpenAsync(token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            await using var command = connection.CreateCommand();
            command.CommandText = operation.Sql;
            for (int i = 0; i < operation.Parameters.Length; i++)
            {
                var descriptor = operation.Parameters[i];
                var parameter = command.CreateParameter();
                parameter.ParameterName = "@" + descriptor.Name;
                parameter.DbType = descriptor.Type;
                parameter.IsNullable = descriptor.AllowNull;
                parameter.Value = bound[i];
                command.Parameters.Add(parameter);
            }

            token.ThrowIfCancellationRequested();
            if (access == DatabaseAccess.Select) return await ReadRowsAsync(command, token).ConfigureAwait(false);
            int affected = await command.ExecuteNonQueryAsync(token).ConfigureAwait(false);
            if (includeResult)
            {
                token.ThrowIfCancellationRequested();
                var id = operation.ReadLastInsertId is null ? null : await operation.ReadLastInsertId(command, token).ConfigureAwait(false);
                token.ThrowIfCancellationRequested();
                return ExecuteResult(affected, id);
            }
            return JsonSerializer.SerializeToElement(affected, DesktopJson.Default.Int32);
        }
        catch (Exception error) { throw PublicFailure(error, token); }
    }

    private static JsonElement ExecuteResult(int affected, object? id)
    {
        var buffer = new DatabaseBuffer();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            writer.WriteNumber("rowsAffected", affected);
            writer.WritePropertyName("lastInsertId");
            if (id is null or DBNull) writer.WriteNullValue();
            else if (id is BigInteger integer && integer.GetByteCount() > MaximumJsonBytes / 2) throw new DatabaseLimitException();
            else if (id is byte or sbyte or short or ushort or int or uint or long or ulong or BigInteger)
                WriteResultText(writer, ((IFormattable)id).ToString(null, CultureInfo.InvariantCulture)!);
            else throw new InvalidOperationException("The insert ID reader must return an integer or null.");
            writer.WriteEndObject();
        }
        using var json = JsonDocument.Parse(buffer.WrittenMemory);
        return json.RootElement.Clone();
    }

    internal async Task InitializeAsync(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        try
        {
            if (await EnsureInitializedAsync(token).ConfigureAwait(false)) return;
            await using var connection = await OpenAsync(token).ConfigureAwait(false);
        }
        catch (Exception error) { throw PublicFailure(error, token); }
    }

    private async Task<bool> EnsureInitializedAsync(CancellationToken token)
    {
        if (Volatile.Read(ref initialized)) return false;
        await migrationGate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            if (initialized) return false;
            token.ThrowIfCancellationRequested();
            await using (var connection = await OpenAsync(token).ConfigureAwait(false))
                await DesktopDatabaseMigrations.ApplyAsync(connection, name, dialect, migrations, token).ConfigureAwait(false);
            Volatile.Write(ref initialized, true);
            return true;
        }
        finally { migrationGate.Release(); }
    }

    private async Task<DbConnection> OpenAsync(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var connection = createConnection() ?? throw new InvalidOperationException("The factory did not return a database connection.");
        try
        {
            if (connection.State != ConnectionState.Closed)
                throw new InvalidOperationException("The connection factory must create a closed connection.");
            await connection.OpenAsync(token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            return connection;
        }
        catch
        {
            await connection.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    private static Exception PublicFailure(Exception error, CancellationToken token)
    {
        if (token.IsCancellationRequested) return new OperationCanceledException(token);
        // Providers can include SQL, parameters and credentials in their exceptions.
        return error is DatabaseLimitException or DatabaseMigrationException ? error : new InvalidOperationException("The database operation failed.");
    }

    private static object[] ReadArguments(DatabaseParameter[] parameters, JsonElement values)
    {
        if (values.ValueKind != JsonValueKind.Object)
            throw new ArgumentException("Supply database parameter values in a JSON object.", nameof(values));

        var buffer = new DatabaseBuffer();
        using (var writer = new Utf8JsonWriter(buffer)) values.WriteTo(writer);

        var byName = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        foreach (var value in values.EnumerateObject())
            if (byName.Count == parameters.Length || !byName.TryAdd(value.Name, value.Value))
                throw new ArgumentException("Supply exactly the declared database parameters, once each.", nameof(values));
        var bound = new object[parameters.Length];
        for (int i = 0; i < bound.Length; i++)
        {
            var descriptor = parameters[i];
            if (!byName.TryGetValue(descriptor.Name, out var value))
                throw new ArgumentException("Supply exactly the declared database parameters, once each.", nameof(values));
            bound[i] = ReadArgument(descriptor, value);
        }
        return bound;
    }

    private static object ReadArgument(DatabaseParameter descriptor, JsonElement value)
    {
        if (value.ValueKind == JsonValueKind.Null && descriptor.AllowNull) return DBNull.Value;
        if (descriptor.Type == DbType.Boolean && value.ValueKind is JsonValueKind.True or JsonValueKind.False)
            return value.GetBoolean();
        if (value.ValueKind == JsonValueKind.Number && ReadNumber(descriptor.Type, value) is { } number)
            return number;
        if (value.ValueKind == JsonValueKind.String && ReadString(descriptor.Type, value) is { } textValue)
            return textValue;
        throw new ArgumentException("A database parameter value did not match its declared type.");
    }

    private static object? ReadNumber(DbType type, JsonElement value) => type switch
    {
        DbType.Byte when value.TryGetByte(out byte number) => number,
        DbType.SByte when value.TryGetSByte(out sbyte number) => number,
        DbType.Int16 when value.TryGetInt16(out short number) => number,
        DbType.UInt16 when value.TryGetUInt16(out ushort number) => number,
        DbType.Int32 when value.TryGetInt32(out int number) => number,
        DbType.UInt32 when value.TryGetUInt32(out uint number) => number,
        DbType.Int64 when value.TryGetInt64(out long number) && number is >= -MaximumSafeInteger and <= MaximumSafeInteger => number,
        DbType.UInt64 when value.TryGetUInt64(out ulong number) && number <= (ulong)MaximumSafeInteger => number,
        DbType.Single when value.TryGetSingle(out float number) && float.IsFinite(number) => number,
        DbType.Double when value.TryGetDouble(out double number) && double.IsFinite(number) => number,
        _ => null
    };

    private static object? ReadString(DbType type, JsonElement value)
    {
        if (type == DbType.Binary) return value.TryGetBytesFromBase64(out var bytes) ? bytes : null;
        string text = value.GetString()!;
        return type switch
        {
            DbType.String or DbType.StringFixedLength or DbType.AnsiString or DbType.AnsiStringFixedLength or DbType.Xml => text,
            DbType.Int64 when long.TryParse(text, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out long number) => number,
            DbType.UInt64 when ulong.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out ulong number) => number,
            DbType.Decimal or DbType.Currency or DbType.VarNumeric when TryReadDecimal(text, out decimal number) => number,
            DbType.Guid when Guid.TryParseExact(text, "D", out var guid) => guid,
            DbType.Date when DateOnly.TryParseExact(text, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date)
                => date.ToDateTime(TimeOnly.MinValue),
            DbType.Time when TimeOnly.TryParseExact(text, TimeFormats, CultureInfo.InvariantCulture, DateTimeStyles.None, out var time)
                => time.ToTimeSpan(),
            DbType.DateTime or DbType.DateTime2 when HasTime(text) && value.TryGetDateTime(out var date) && date.Kind != DateTimeKind.Local => date,
            DbType.DateTimeOffset when HasTime(text) && HasOffset(text) && value.TryGetDateTimeOffset(out var date) => date,
            _ => null
        };
    }

    private static bool HasTime(string value) => value.Length > 10 && value[10] == 'T';

    private static bool HasOffset(string value) => value.EndsWith('Z') ||
        (value.Length >= 22 && value[^6] is '+' or '-' && value[^3] == ':');

    private static bool TryReadDecimal(string text, out decimal value)
    {
        value = default;
        if (text.Length is 0 or > 64 || !decimal.TryParse(text, NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint,
                CultureInfo.InvariantCulture, out value)) return false;
        // Decimal.TryParse can silently round when a string has more precision than Decimal stores.
        return NormalizeDecimal(text) == NormalizeDecimal(value.ToString(CultureInfo.InvariantCulture));
    }

    private static string NormalizeDecimal(ReadOnlySpan<char> text)
    {
        bool negative = text[0] == '-';
        if (text[0] is '+' or '-') text = text[1..];
        int point = text.IndexOf('.');
        var integer = (point < 0 ? text : text[..point]).TrimStart('0');
        var fraction = point < 0 ? default : text[(point + 1)..].TrimEnd('0');
        string digits = integer.IsEmpty ? "0" : integer.ToString();
        if (!fraction.IsEmpty) digits += "." + fraction.ToString();
        return negative && digits != "0" ? "-" + digits : digits;
    }

    private static async Task<JsonElement> ReadRowsAsync(DbCommand command, CancellationToken token)
    {
        await using var reader = await command.ExecuteReaderAsync(CommandBehavior.SingleResult, token).ConfigureAwait(false);
        if (reader.FieldCount > MaximumColumns) throw new DatabaseLimitException();
        var columns = new string[reader.FieldCount];
        var names = new HashSet<string>(StringComparer.Ordinal);
        for (int i = 0; i < columns.Length; i++)
        {
            var name = reader.GetName(i);
            if (name.Length > MaximumJsonBytes) throw new DatabaseLimitException();
            if (!names.Add(name)) throw new InvalidOperationException("Database result columns must have unique names.");
            columns[i] = name;
        }

        var buffer = new DatabaseBuffer();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartArray();
            int rows = 0;
            while (await reader.ReadAsync(token).ConfigureAwait(false))
            {
                token.ThrowIfCancellationRequested();
                if (++rows > MaximumRows) throw new DatabaseLimitException();
                writer.WriteStartObject();
                for (int i = 0; i < columns.Length; i++)
                {
                    writer.WritePropertyName(columns[i]);
                    WriteResultValue(writer, reader.GetValue(i));
                    if (writer.BytesCommitted + writer.BytesPending > MaximumJsonBytes)
                        throw new DatabaseLimitException();
                }
                writer.WriteEndObject();
            }
            writer.WriteEndArray();
        }
        token.ThrowIfCancellationRequested();
        using var json = JsonDocument.Parse(buffer.WrittenMemory);
        return json.RootElement.Clone();
    }

    private static void WriteResultValue(Utf8JsonWriter writer, object? value)
    {
        switch (value)
        {
            case null or DBNull: writer.WriteNullValue(); break;
            case bool item: writer.WriteBooleanValue(item); break;
            case byte item: writer.WriteNumberValue((int)item); break;
            case sbyte item: writer.WriteNumberValue((int)item); break;
            case short item: writer.WriteNumberValue((int)item); break;
            case ushort item: writer.WriteNumberValue((int)item); break;
            case int item: writer.WriteNumberValue(item); break;
            case uint item: writer.WriteNumberValue(item); break;
            case long item: writer.WriteStringValue(item.ToString(CultureInfo.InvariantCulture)); break;
            case ulong item: writer.WriteStringValue(item.ToString(CultureInfo.InvariantCulture)); break;
            case decimal item: writer.WriteStringValue(item.ToString(CultureInfo.InvariantCulture)); break;
            case BigInteger item:
                if (item.GetByteCount() > MaximumJsonBytes / 2) throw new DatabaseLimitException();
                WriteResultText(writer, item.ToString(CultureInfo.InvariantCulture));
                break;
            case float item when float.IsFinite(item): writer.WriteNumberValue(item); break;
            case double item when double.IsFinite(item): writer.WriteNumberValue(item); break;
            case string item: WriteResultText(writer, item); break;
            case char item: writer.WriteStringValue(item.ToString()); break;
            case Guid item: writer.WriteStringValue(item); break;
            case DateTime item: writer.WriteStringValue(item); break;
            case DateTimeOffset item: writer.WriteStringValue(item); break;
            case DateOnly item: writer.WriteStringValue(item.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)); break;
            case TimeOnly item: writer.WriteStringValue(item.ToString("HH:mm:ss.fffffff", CultureInfo.InvariantCulture)); break;
            case TimeSpan item: writer.WriteStringValue(item.ToString("c", CultureInfo.InvariantCulture)); break;
            case byte[] item: WriteResultBytes(writer, item); break;
            case Memory<byte> item: WriteResultBytes(writer, item.Span); break;
            case ReadOnlyMemory<byte> item: WriteResultBytes(writer, item.Span); break;
            default: throw new InvalidOperationException("A database column returned an unsupported value.");
        }
    }

    private static void WriteResultText(Utf8JsonWriter writer, string value)
    {
        if (value.Length > MaximumJsonBytes) throw new DatabaseLimitException();
        writer.WriteStringValue(value);
    }

    private static void WriteResultBytes(Utf8JsonWriter writer, ReadOnlySpan<byte> value)
    {
        if (value.Length > MaximumJsonBytes / 4 * 3) throw new DatabaseLimitException();
        writer.WriteBase64StringValue(value);
    }

    private sealed class DatabaseBuffer : IBufferWriter<byte>
    {
        private readonly ArrayBufferWriter<byte> bytes = new();
        internal ReadOnlyMemory<byte> WrittenMemory => bytes.WrittenMemory;

        public void Advance(int count)
        {
            if (count > MaximumJsonBytes - bytes.WrittenCount) throw new DatabaseLimitException();
            bytes.Advance(count);
        }

        public Memory<byte> GetMemory(int sizeHint = 0)
        {
            CheckSizeHint(sizeHint);
            return bytes.GetMemory(sizeHint);
        }

        public Span<byte> GetSpan(int sizeHint = 0) => GetMemory(sizeHint).Span;

        private void CheckSizeHint(int sizeHint)
        {
            // The writer can reserve space for worst-case JSON escaping before committing the actual bytes.
            if (sizeHint > 6 * MaximumJsonBytes + 4096 - bytes.WrittenCount) throw new DatabaseLimitException();
        }
    }
}
