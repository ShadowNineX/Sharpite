using System.Text.Json;

namespace Sharpite;

public sealed partial class WindowOptions
{
    private sealed record DatabaseGrant(DatabaseAccess Access, string[] Statements);
    private readonly Dictionary<string, List<DatabaseGrant>> databaseGrants = new(StringComparer.Ordinal);

    /// <summary>Allows a trusted local document to call registered statements in a named database.</summary>
    /// <param name="name">The database registered by the app.</param>
    /// <param name="access">The statement operations the document may call.</param>
    /// <param name="statements">Allowed statement names. An empty list grants all statements of the allowed operations.</param>
    /// <returns>These options.</returns>
    public WindowOptions AllowDatabase(string name, DatabaseAccess access, params string[] statements)
    {
        DatabaseOptions.ValidateName(name);
        ArgumentNullException.ThrowIfNull(statements);
        if (access == DatabaseAccess.None || (access & ~(DatabaseAccess.Select | DatabaseAccess.Execute)) != 0)
            throw new ArgumentOutOfRangeException(nameof(access));
        var names = statements.ToArray();
        foreach (var statement in names) DatabaseOptions.ValidateName(statement);
        if (!databaseGrants.TryGetValue(name, out var grants)) databaseGrants.Add(name, grants = []);
        grants.Add(new(access, names));
        return this;
    }

    internal bool HasDatabaseAccess(DatabaseAccess access) =>
        databaseGrants.Values.Any(grants => grants.Any(grant => (grant.Access & access) != 0));

    internal bool AllowsDatabase(string name, string statement, DatabaseAccess access) =>
        databaseGrants.TryGetValue(name, out var grants) && grants.Any(grant =>
            (grant.Access & access) != 0 && (grant.Statements.Length == 0 || grant.Statements.Contains(statement, StringComparer.Ordinal)));
}

public sealed partial class SharpiteApp
{
    /// <summary>Opens a registered database and applies any pending migrations before returning.</summary>
    /// <param name="name">The registered database name.</param>
    /// <param name="cancellationToken">Cancels preparation when supported by the configured provider.</param>
    /// <returns>A task that completes once the database is ready.</returns>
    public async Task InitializeDatabaseAsync(string name, CancellationToken cancellationToken = default)
    {
        DatabaseOptions.ValidateName(name);
        var database = FindDatabase(name) ?? throw new KeyNotFoundException($"No database with the name '{name}' is registered.");
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, stopped.Token);
        await Task.Run(() => database.InitializeAsync(lifetime.Token), lifetime.Token).ConfigureAwait(false);
    }

    internal DesktopDatabase? FindDatabase(string name) => builder.Databases.GetValueOrDefault(name);
}

public sealed partial class Window
{
    private Export? ResolveDatabase(DesktopMethod method, Document sender)
    {
        var access = method.Name == DesktopMethod.SqlSelect ? DatabaseAccess.Select : DatabaseAccess.Execute;
        if (!IsLocalDesktopPage || !Options.HasDatabaseAccess(access)) return null;
        return new(null, true, (_, args, token) => Invoke(args, null, token))
        {
            InvokeOptional = (_, args, omitted, token) => Invoke(args, omitted, token)
        };

        async ValueTask<JsonElement> Invoke(JsonElement args, string? omitted, CancellationToken token)
        {
            method.SuppliedCount(args.GetArrayLength(), omitted);
            var name = args[0].GetString() ?? throw new ArgumentException("Expected a database name.");
            var statement = args[1].GetString() ?? throw new ArgumentException("Expected a database statement name.");
            var database = await app.OnUiAsync(() =>
            {
                token.ThrowIfCancellationRequested();
                if (document != sender || !IsLocalDesktopPage) throw new OperationCanceledException();
                if (!Options.AllowsDatabase(name, statement, access) || app.FindDatabase(name) is not { } registered ||
                    !registered.Contains(statement, access))
                    throw new DatabaseAccessException();
                return registered;
            }).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            return await database.RunAsync(statement, access, args[2], token,
                includeResult: method.Name == DesktopMethod.SqlExecuteWithResult).ConfigureAwait(false);
        }
    }
}

internal sealed class DatabaseAccessException : Exception;
