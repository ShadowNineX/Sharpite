using System.Data;
using System.Data.Common;
using System.Text.RegularExpressions;
using MySqlConnector;
using Npgsql;
using Sharpite;
using Sharpite.Samples;

if (Environment.GetEnvironmentVariable("GITHUB_ACTIONS") != "true" ||
    Environment.GetEnvironmentVariable("RUNNER_ENVIRONMENT") != "github-hosted" ||
    Environment.GetEnvironmentVariable("RUNNER_OS") != "Linux" ||
    Environment.GetEnvironmentVariable("SHARPITE_CI_RUNNER") != "github-hosted")
    throw new InvalidOperationException("Server SQL probe is restricted to disposable GitHub-hosted Linux runners.");
var pg = new NpgsqlConnectionStringBuilder(Environment.GetEnvironmentVariable("SHARPITE_POSTGRES_CONNECTION") ?? throw new InvalidOperationException("Missing PostgreSQL settings."));
var mysql = new MySqlConnectionStringBuilder(Environment.GetEnvironmentVariable("SHARPITE_MYSQL_CONNECTION") ?? throw new InvalidOperationException("Missing MySQL settings."));
var root = Path.GetFullPath(Environment.GetEnvironmentVariable("SHARPITE_CI_SQL_ROOT") ?? "");
var temp = Path.GetFullPath(Environment.GetEnvironmentVariable("RUNNER_TEMP") ?? "");
if (!root.StartsWith(Path.TrimEndingDirectorySeparator(temp) + Path.DirectorySeparatorChar, StringComparison.Ordinal) ||
    !Directory.Exists(root) || new DirectoryInfo(root).LinkTarget is not null)
    throw new InvalidOperationException("Expected a private SQL directory under runner temp.");
static void Validate(string? database)
{
    if (database is null || !Regex.IsMatch(database, @"\Asharpite_ci_[0-9a-f]{16,32}\z",
        RegexOptions.NonBacktracking, TimeSpan.FromSeconds(1)))
        throw new InvalidOperationException("Expected a dedicated CI database.");
}
Validate(pg.Database);
Validate(mysql.Database);
if (pg.Host != root || pg.Username != "sharpite" || !string.IsNullOrEmpty(pg.Password) ||
    mysql.Server != Path.Combine(root, "mysql", "mysql.sock") || mysql.ConnectionProtocol != MySqlConnectionProtocol.UnixSocket ||
    mysql.UserID != "sharpite" || !string.IsNullOrEmpty(mysql.Password))
    throw new InvalidOperationException("Expected private local SQL sockets and CI-only accounts.");
pg.Pooling = false;
mysql.Pooling = false;
var builder = SharpiteApp.CreateBuilder(args).Identity("org.sharpite.fixture.serversql", "Server SQL probe")
    .AddDatabase("postgres", () => new NpgsqlConnection(pg.ConnectionString), db => db
        .UseMigrationDialect(DatabaseDialect.PostgreSql)
        .AddMigration(1, "CREATE TABLE probe (id BIGINT PRIMARY KEY)")
        .AddMigration(2, "ALTER TABLE probe ADD COLUMN marker INTEGER NOT NULL DEFAULT 7")
        .Execute("insert", "INSERT INTO probe(id) VALUES (@id)", new DatabaseParameter("id", DbType.Int64))
        .Execute("no-op", "UPDATE probe SET marker = marker WHERE id = -1")
        .Select("rows", "SELECT id, marker FROM probe")
        .Select("journal", "SELECT migration_version, dirty FROM __sharpite_schema_migrations ORDER BY migration_version"))
    .AddDatabase("mysql", () => new MySqlConnection(mysql.ConnectionString), db => db
        .UseMigrationDialect(DatabaseDialect.MySql)
        .AddMigration(1, "CREATE TABLE probe (id BIGINT NOT NULL AUTO_INCREMENT PRIMARY KEY, large_value BIGINT NOT NULL)")
        .AddMigration(2, "ALTER TABLE probe ADD COLUMN marker INTEGER NOT NULL DEFAULT 7")
        .ExecuteWithLastInsertId("insert", "INSERT INTO probe(large_value) VALUES (@id)",
            (command, _) => ValueTask.FromResult<object?>(((MySqlCommand)command).LastInsertedId), new DatabaseParameter("id", DbType.Int64))
        .Select("rows", "SELECT id, large_value, marker FROM probe")
        .Select("journal", "SELECT migration_version, dirty FROM __sharpite_schema_migrations ORDER BY migration_version"))
    .MainWindow(w => w.AllowDatabase("postgres", DatabaseAccess.Select | DatabaseAccess.Execute)
        .AllowDatabase("mysql", DatabaseAccess.Select | DatabaseAccess.Execute))
    .Window("denied", w => w.Navigate("/?denied"));
using var app = builder.CaptureFrontendErrors().Build();
Environment.ExitCode = 1;
using var smoke = new SmokeTest(TimeProvider.System, 45, error =>
{
    if (error is null) { Console.WriteLine("PASS: PostgreSQL and MySQL migrations, scoped SQL and insert ID"); Environment.ExitCode = 0; }
    else Console.Error.WriteLine("Server SQL probe failed.");
    app.Quit();
});
Probe.Watch = smoke;
app.Error += error => { if (error.Source is "frontend" or "callback" or "native" or "webview") smoke.Fail("desktop error"); };
app.WindowReady += window => { if (window.Name == "main") smoke.Begin("server database checks"); };
app.Run();

/// <summary>Collects the two local document results.</summary>
public static class Probe
{
    internal static SmokeTest Watch = null!;
    private static int completed;
    /// <summary>Reports one document's outcome.</summary>
    /// <param name="check">A non-sensitive fixture stage on failure, otherwise null.</param>
    [JsFunction] public static void Finish(string? check)
    {
        if (check is not null)
        {
            if (check is "window grants" or "PostgreSQL insert and migrations" or "PostgreSQL count without ID"
                or "MySQL insert, migrations and ID" or "integer and default values"
                or "postgres journal and statement grants" or "mysql journal and statement grants")
                Console.Error.WriteLine($"Failed SQL stage: {check}");
            Watch.Fail("SQL assertion failed");
            return;
        }
        if (Interlocked.Increment(ref completed) == 2) Watch.Pass();
    }
}
