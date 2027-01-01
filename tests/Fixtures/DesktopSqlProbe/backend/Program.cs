using System.Collections.Concurrent;
using System.Data;
using Microsoft.Data.Sqlite;
using Sharpite;
using Sharpite.Samples;

if (args is not [var workDirectory, "base" or "upgrade" or "rollback" or "drift" or "erased", ..])
    throw new ArgumentException("Supply a disposable database directory and a fixture phase.");

var phase = args[1];
var directory = Directory.CreateDirectory(Path.GetFullPath(workDirectory)).FullName;
var connectionString = new SqliteConnectionStringBuilder
{
    DataSource = Path.Combine(directory, "desktop-sql-probe.db"),
    Pooling = false,
}.ToString();

const string initial = """
    CREATE TABLE notes (
        id INTEGER PRIMARY KEY,
        title TEXT NOT NULL,
        score INTEGER NOT NULL,
        details TEXT,
        content BLOB NOT NULL
    );
    CREATE TABLE insert_probe (id INTEGER PRIMARY KEY)
    """;
const string addTag = "ALTER TABLE notes ADD COLUMN tag TEXT NOT NULL DEFAULT 'updated'";
var builder = SharpiteApp.CreateBuilder(args).Identity("org.sharpite.fixture.sql", "Sharpite SQL probe")
    .UseBackend(args.Contains("--chromium") ? WebViewBackend.Chromium : WebViewBackend.System)
    .AddDatabase("library", () => new SqliteConnection(connectionString), database =>
    {
        database.UseMigrationDialect(DatabaseDialect.Sqlite)
            .Select("entries", "SELECT id, title, score, details, content FROM notes ORDER BY id")
            .Select("only-main", "SELECT 'private result' AS value")
            .Select("oversized", """
                WITH RECURSIVE counter(n) AS (VALUES (1) UNION ALL SELECT n + 1 FROM counter WHERE n < 4096)
                SELECT n FROM counter
                """)
            .Execute("insert", "INSERT INTO notes(title, score, details, content) VALUES (@title, @score, @details, @content)",
                new("title", DbType.String), new("score", DbType.Int64), new("details", DbType.String, AllowNull: true),
                new("content", DbType.Binary))
            .Execute("no-op", "UPDATE notes SET title = title WHERE id = -1")
            .ExecuteWithLastInsertId("insert-large", "INSERT INTO insert_probe(id) VALUES (@id)", (command, _) =>
            {
                Interlocked.Increment(ref SqlProbe.IdReads);
                var connection = (SqliteConnection)command.Connection!;
                return ValueTask.FromResult<object?>(SQLitePCL.raw.sqlite3_last_insert_rowid(connection.Handle!));
            }, new DatabaseParameter("id", DbType.Int64))
            .ExecuteWithLastInsertId("invalid-id", "UPDATE notes SET title = title WHERE id = -1",
                (_, _) => ValueTask.FromResult<object?>(1.5))
            .ExecuteWithLastInsertId("failing-id", "UPDATE notes SET title = title WHERE id = -1",
                (_, _) => throw new InvalidOperationException("private provider detail"));
        if (phase != "erased") database.AddMigration(1, phase == "drift" ? initial + " " : initial);
        if (phase is not ("base" or "erased"))
            database.AddMigration(2, addTag).Select("tag", "SELECT tag FROM notes WHERE id = 1");
        if (phase == "rollback")
            database.AddMigration(3, """
                CREATE TABLE unfinished_sql_probe (id INTEGER NOT NULL);
                INSERT INTO missing_probe_table (id) VALUES (1);
                """);
    })
    .MainWindow(window => window.Size(500, 300).AllowDatabase("library", DatabaseAccess.Select | DatabaseAccess.Execute))
    .Window("reader", window => window.Size(450, 260).Navigate("/?role=reader")
        .AllowDatabase("library", DatabaseAccess.Select, "entries"))
    .Window("denied", window => window.Size(450, 260).Navigate("/?role=denied"));

await using var app = builder.CaptureFrontendErrors().Build();
if (phase is "rollback" or "drift" or "erased")
{
    try { await app.InitializeDatabaseAsync("library"); }
    catch (InvalidOperationException ex) when (ex.Message.Contains(
        phase == "rollback" ? "Migration 3" : "migration history", StringComparison.Ordinal))
    {
        using var connection = new SqliteConnection(connectionString);
        connection.Open();
        using var check = connection.CreateCommand();
        check.CommandText = "SELECT COUNT(*) FROM sqlite_schema WHERE name = 'unfinished_sql_probe'";
        if (Convert.ToInt64(check.ExecuteScalar(), System.Globalization.CultureInfo.InvariantCulture) != 0)
            throw new InvalidOperationException("The failing migration left a table behind.");
        check.CommandText = "SELECT COUNT(*) FROM __sharpite_schema_migrations";
        if (Convert.ToInt64(check.ExecuteScalar(), System.Globalization.CultureInfo.InvariantCulture) != 2)
            throw new InvalidOperationException("A rejected migration changed the recorded history.");
        check.CommandText = "SELECT tag FROM notes WHERE id = 1";
        if (!Equals(check.ExecuteScalar(), "updated"))
            throw new InvalidOperationException("An earlier migration or row changed.");
        Console.WriteLine($"PASS: SQL {phase} preserved the upgraded SQLite database.");
        return;
    }
    throw new InvalidOperationException($"Expected SQL {phase} detection.");
}

Environment.ExitCode = 1;
using var smoke = new SmokeTest(TimeProvider.System, 30, error =>
{
    if (error is null)
    {
        Console.WriteLine($"PASS: generated {phase} SQLite calls, local window grants and data conversion.");
        Environment.ExitCode = 0;
    }
    else Console.Error.WriteLine(error);
    app.Quit();
});
SqlProbe.Watch = smoke;
SqlProbe.CurrentPhase = phase;
var readyWindows = new HashSet<string>(StringComparer.Ordinal);
app.WindowReady += window =>
{
    readyWindows.Add(window.Name);
    string ready = string.Join(", ", readyWindows.Order(StringComparer.Ordinal));
    string check = $"SQL checks in the three local documents (ready: {ready})";
    if (window.Name == "main") smoke.Begin(check);
    else if (!smoke.WaitingFor(check)) smoke.PageLoaded($"the main SQL document to load (ready: {ready})");
};
app.Error += error => smoke.Fail($"{error.Source} ({error.WindowName ?? "app"}): {error.Message}");
app.Run();

/// <summary>Reports the result of the SQL integration fixture.</summary>
public static class SqlProbe
{
    internal static SmokeTest Watch = null!;
    internal static string CurrentPhase = "";
    internal static int IdReads;
    private static readonly ConcurrentDictionary<string, byte> Passed = new(StringComparer.Ordinal);

    /// <summary>Returns the schema phase the page should check.</summary>
    [JsFunction]
    public static string SqlPhase() => CurrentPhase;

    /// <summary>Returns the number of application insert ID callbacks.</summary>
    [JsFunction]
    public static int SqlIdReads() => Volatile.Read(ref IdReads);

    /// <summary>Reports one local window's SQL assertions.</summary>
    [JsFunction]
    public static void SqlFinish(string role, string? error)
    {
        if (error is not null) { Watch.Fail($"{role}: {error}"); return; }
        if (role is not ("main" or "reader" or "denied") || !Passed.TryAdd(role, 0))
        {
            Watch.Fail("Unexpected SQL fixture report.");
            return;
        }
        if (Passed.Count == 3) Watch.Pass();
    }
}
