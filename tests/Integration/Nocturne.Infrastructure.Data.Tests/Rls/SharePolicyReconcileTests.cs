using System.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;
using Nocturne.Infrastructure.Data.Extensions;
using Nocturne.Infrastructure.Data.Security;
using Nocturne.Tests.Shared.Infrastructure;
using Npgsql;

namespace Nocturne.Infrastructure.Data.Tests.Rls;

/// <summary>
/// <see cref="DatabaseInitializationExtensions.ReconcileShareRlsPoliciesAsync(string, ILogger, CancellationToken)"/>
/// changes only the tables whose policy differs from this build's, makes the same policies the
/// drop-and-create on every table made, and waits for a table's lock a bounded time.
/// </summary>
[Trait("Category", "Integration")]
public class SharePolicyReconcileTests(SharePolicyReconcileTests.Database db)
    : IClassFixture<SharePolicyReconcileTests.Database>
{
    public sealed class Database() : MigratedDatabase("share_reconcile");

    private static readonly LockRetry Fast = new(TimeSpan.FromMilliseconds(200), 2, TimeSpan.FromMilliseconds(50));

    private static readonly IReadOnlyList<string> Tables = ReadTables();

    private const string Probe = "sensor_glucose";

    [Fact]
    public async Task It_makes_the_policies_the_drop_and_create_on_every_table_made()
    {
        await ReconcileAsync();
        var reconciled = await SnapshotAsync();

        await using (var conn = await OpenAsync())
        {
            foreach (var table in Tables)
            {
                await ExecuteAsync(conn, DatabaseInitializationExtensions.SharePolicySqlFor(table));
            }
        }

        var dropAndCreate = await SnapshotAsync();
        dropAndCreate.Should().Equal(reconciled);

        (await ReconcileAsync()).Should().Be(Tables.Count, "a policy with no comment was not made by this reconciler, so it is made again");
        (await SnapshotAsync()).Should().Equal(reconciled);
    }

    [Fact]
    public async Task A_second_run_touches_no_table()
    {
        await ReconcileAsync();
        var before = await PolicyOidsAsync();

        (await ReconcileAsync()).Should().Be(0);

        (await PolicyOidsAsync()).Should().Equal(before, "a policy made again would have a new oid");
    }

    [Fact]
    public async Task A_policy_changed_by_hand_is_made_again()
    {
        await ReconcileAsync();
        var reconciled = await SnapshotAsync();
        await using (var conn = await OpenAsync())
        {
            await ExecuteAsync(conn, $"ALTER POLICY {ShareRlsPolicy.PolicyName} ON {Probe} USING (true)");
        }

        (await ReconcileAsync()).Should().Be(1);

        (await SnapshotAsync()).Should().Equal(reconciled);
    }

    [Fact]
    public async Task A_table_whose_row_level_security_is_no_longer_forced_is_made_again()
    {
        await ReconcileAsync();
        var reconciled = await SnapshotAsync();
        await using (var conn = await OpenAsync())
        {
            await ExecuteAsync(conn, $"ALTER TABLE {Probe} NO FORCE ROW LEVEL SECURITY");
        }

        (await ReconcileAsync()).Should().Be(1);

        (await SnapshotAsync()).Should().Equal(reconciled);
    }

    [Fact]
    public async Task A_lock_held_on_a_table_it_need_not_change_does_not_hold_it_up()
    {
        await ReconcileAsync();
        await using var holder = await OpenAsync();
        await using var holding = await holder.BeginTransactionAsync();
        await ExecuteAsync(holder, $"LOCK TABLE {Probe} IN ACCESS EXCLUSIVE MODE", holding);

        var clock = Stopwatch.StartNew();
        var changed = await ReconcileAsync(Fast);

        changed.Should().Be(0);
        clock.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(10));
    }

    [Fact]
    public async Task A_lock_held_on_a_table_it_must_change_fails_after_a_bounded_wait_and_the_next_run_finishes()
    {
        await ReconcileAsync();
        var reconciled = await SnapshotAsync();
        await using (var conn = await OpenAsync())
        {
            await ExecuteAsync(conn, $"ALTER POLICY {ShareRlsPolicy.PolicyName} ON {Probe} USING (true)");
        }

        await using (var holder = await OpenAsync())
        {
            // A backup or a long report: a reader's lock, which the policy change has to wait for.
            await using var holding = await holder.BeginTransactionAsync();
            await ExecuteAsync(holder, $"LOCK TABLE {Probe} IN ACCESS SHARE MODE", holding);

            var clock = Stopwatch.StartNew();
            var reconcile = () => ReconcileAsync(Fast);

            (await reconcile.Should().ThrowAsync<InvalidOperationException>())
                .WithMessage($"The share policy of {Probe} could not take a table lock in 2 attempts*");
            clock.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(10));
        }

        (await ReconcileAsync()).Should().Be(1);
        (await SnapshotAsync()).Should().Equal(reconciled);
    }

    private Task<int> ReconcileAsync(LockRetry? retry = null) =>
        DatabaseInitializationExtensions.ReconcileShareRlsPoliciesAsync(
            db.MigratorConnectionString, NullLogger.Instance, retry ?? LockRetry.BesideServing, CancellationToken.None);

    /// <summary>Every property of each table's policy that decides what it lets through, one line per table.</summary>
    private async Task<List<string>> SnapshotAsync()
    {
        await using var conn = await OpenAsync();
        await using var cmd = new NpgsqlCommand("""
            SELECT concat_ws(' | ', c.relname, c.relrowsecurity, c.relforcerowsecurity, p.polpermissive,
                             p.polcmd::text, p.polroles::text, pg_get_expr(p.polqual, p.polrelid),
                             coalesce(pg_get_expr(p.polwithcheck, p.polrelid), '-'))
            FROM pg_class c
            JOIN pg_namespace n ON n.oid = c.relnamespace AND n.nspname = 'public'
            LEFT JOIN pg_policy p ON p.polrelid = c.oid AND p.polname = @policy
            WHERE c.relkind = 'r' AND c.relname = ANY(@tables)
            ORDER BY c.relname
            """, conn);
        cmd.Parameters.AddWithValue("policy", ShareRlsPolicy.PolicyName);
        cmd.Parameters.AddWithValue("tables", Tables.ToArray());
        var rows = new List<string>();
        await using var reader = await cmd.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            rows.Add(reader.GetString(0));
        }

        rows.Should().HaveCount(Tables.Count);
        return rows;
    }

    private async Task<List<long>> PolicyOidsAsync()
    {
        await using var conn = await OpenAsync();
        await using var cmd = new NpgsqlCommand(
            "SELECT oid::bigint FROM pg_policy WHERE polname = @policy ORDER BY polrelid", conn);
        cmd.Parameters.AddWithValue("policy", ShareRlsPolicy.PolicyName);
        var oids = new List<long>();
        await using var reader = await cmd.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            oids.Add(reader.GetInt64(0));
        }

        return oids;
    }

    private async Task<NpgsqlConnection> OpenAsync()
    {
        var conn = new NpgsqlConnection(db.MigratorConnectionString);
        await conn.OpenAsync();
        return conn;
    }

    private static async Task ExecuteAsync(NpgsqlConnection conn, string sql, NpgsqlTransaction? transaction = null)
    {
        await using var cmd = new NpgsqlCommand(sql, conn, transaction);
        await cmd.ExecuteNonQueryAsync();
    }

    private static IReadOnlyList<string> ReadTables()
    {
        using var context = new NocturneDbContext(new DbContextOptionsBuilder<NocturneDbContext>()
            .UseNpgsql("Host=localhost")
            .Options);
        var tables = ShareRlsPolicy.TenantScopedTableNames(context.Model);
        tables.Should().Contain(Probe);
        return tables;
    }
}
