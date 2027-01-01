using System.Collections.Concurrent;
using System.Diagnostics;
using Nocturne.Tests.Shared.Infrastructure;
using Npgsql;

namespace Nocturne.API.Tests.Integration.Infrastructure;

/// <summary>Empties tables between tests as <c>TRUNCATE … CASCADE</c> does, but truncates only those that hold rows.</summary>
/// <remarks>
/// A TRUNCATE makes new files for each table and each of its indexes, also when the table is empty, and
/// every connection of the host then plans its queries again. A test writes few of the tables. They are
/// all locked first, so that the rows of a write still in flight are seen: every one at once or none,
/// since work that outlived the last test can hold one table and go on to another.
/// </remarks>
internal static class TableCleanup
{
    /// <summary>The statements for each list of tables: every test database has the same schema.</summary>
    private static readonly ConcurrentDictionary<string, (string Lock, string Filled)> Statements = new();

    public static async Task EmptyAsync(
        NpgsqlConnection conn, IReadOnlyCollection<string> tables, CancellationToken cancellationToken = default)
    {
        var key = string.Join(", ", tables);
        if (!Statements.TryGetValue(key, out var statements))
            Statements[key] = statements = StatementsFor(await WithReferencingAsync(conn, tables));

        await using var transaction = await BeginLockedAsync(conn, statements.Lock, cancellationToken);
        var filled = await conn.QueryAsync(statements.Filled, reader => reader.GetString(0));
        if (filled.Count > 0)
            await conn.ExecuteAsync($"TRUNCATE TABLE {string.Join(", ", filled)} CASCADE");
        await transaction.CommitAsync(cancellationToken);
    }

    private static async Task<NpgsqlTransaction> BeginLockedAsync(
        NpgsqlConnection conn, string lockAll, CancellationToken cancellationToken)
    {
        var waiting = Stopwatch.StartNew();
        while (true)
        {
            var transaction = await conn.BeginTransactionAsync(cancellationToken);
            try
            {
                await conn.ExecuteAsync(lockAll);
                return transaction;
            }
            catch (PostgresException held) when (held.SqlState == PostgresErrorCodes.LockNotAvailable && waiting.Elapsed < Eventually.DefaultPatience)
            {
                await transaction.DisposeAsync();
                await Task.Delay(TimeSpan.FromMilliseconds(20), cancellationToken);
            }
        }
    }

    private static (string, string) StatementsFor(IReadOnlyCollection<string> tables) => (
        $"LOCK TABLE {string.Join(", ", tables)} IN ACCESS EXCLUSIVE MODE NOWAIT",
        string.Join(" UNION ALL ", tables.Select(table => $"SELECT '{table}' WHERE EXISTS (SELECT FROM {table})")));

    /// <summary>The tables, then every table CASCADE reaches from them.</summary>
    private static async Task<List<string>> WithReferencingAsync(NpgsqlConnection conn, IReadOnlyCollection<string> tables)
    {
        // Refuse a stale list outright: a table dropped from the schema otherwise fails every test with the same
        // error, far from its cause.
        var missing = await conn.QueryAsync(
            "SELECT t FROM unnest(@tables) AS t WHERE to_regclass('public.' || t) IS NULL", reader => reader.GetString(0),
            ("tables", tables.ToArray()));
        if (missing.Count > 0)
            throw new InvalidOperationException($"The list of tables to empty names tables the schema no longer has: {string.Join(", ", missing)}");

        var reached = await conn.QueryAsync(
            """
            WITH RECURSIVE reached(id) AS (
                SELECT ('public.' || t)::regclass::oid FROM unnest(@tables) AS t
                UNION
                SELECT c.conrelid FROM pg_constraint c JOIN reached r ON c.confrelid = r.id WHERE c.contype = 'f'
            )
            SELECT id::regclass::text FROM reached
            """,
            reader => reader.GetString(0), ("tables", tables.ToArray()));
        return [.. tables, .. reached.Except(tables).Order(StringComparer.Ordinal)];
    }
}
