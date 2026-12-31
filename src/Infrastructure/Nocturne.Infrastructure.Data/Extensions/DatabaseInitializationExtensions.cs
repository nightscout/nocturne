using System.Data.Common;
using System.Reflection;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Authorization;
using Nocturne.Core.Models.Connectors;
using Nocturne.Infrastructure.Data.Configuration;
using Nocturne.Infrastructure.Data.Interceptors;
using Nocturne.Infrastructure.Data.Security;
using Npgsql;
using Npgsql.EntityFrameworkCore.PostgreSQL.Infrastructure.Internal;

using Nocturne.Infrastructure.Data.Services;
using Nocturne.Infrastructure.Data.Repositories;

namespace Nocturne.Infrastructure.Data.Extensions;

/// <summary>
/// Extension methods for database initialization: migrations, RLS verification,
/// and runtime configuration checks.
/// </summary>
public static class DatabaseInitializationExtensions
{
    /// <summary>
    /// The most migrations one <c>MigrateAsync</c> call applies.
    /// <para>
    /// EF builds every migration of a call before applying the first. Each one holds its Designer
    /// target model, a model of the whole schema at that point, until the call returns. A call's
    /// memory therefore grows with the number of migrations it applies.
    /// </para>
    /// <para>
    /// Each call commits its own transaction, so a failure keeps the calls before it. A
    /// <c>suppressTransaction</c> migration already commits part-way through a single call.
    /// </para>
    /// </summary>
    internal const int MigrationsPerCall = 10;

    /// <summary>
    /// The migrator <see cref="NocturneDbContext"/>, with server notices forwarded to
    /// <paramref name="logger"/>.
    /// <para>
    /// A migration that decides something at runtime — which constraints matched a shape, which
    /// index it had to rebuild, whether it could take a lock before giving up — can only report it
    /// with <c>RAISE NOTICE</c>, and a notice reaches no log by default: the server's
    /// <c>log_min_messages</c> is <c>warning</c>, and Npgsql surfaces it as a connection event with
    /// no subscriber. Forwarding it is the only record such a migration leaves, because one that
    /// completes gets its history row and is never run again.
    /// </para>
    /// <para>
    /// The subscription has to be on the connection EF executes against, which is why this builds
    /// the context rather than configuring the data source.
    /// <c>NpgsqlDataSourceBuilder.UsePhysicalConnectionInitializer</c> looks like the natural hook
    /// and is not one: it hands out a throwaway <see cref="NpgsqlConnection"/> wrapper for
    /// initialisation only, so the handler list dies with that instance and the connection EF later
    /// takes from the pool has none. Subscribing there is silent, not wrong-looking.
    /// </para>
    /// </summary>
    /// <param name="dataSource">The migrator's data source, which the context connects through.</param>
    /// <param name="interceptor">The runtime connection interceptor, attached to the context's connections.</param>
    /// <param name="logger">Receives each server notice as an information entry.</param>
    /// <param name="ceiling">The last migration the context sees (<see cref="MigrationCeiling"/>), or
    /// null for all of them.</param>
    /// <param name="lockRetry">The lock timeout each of its transactions sets, or null for none.</param>
    /// <param name="requireOverlapSafe">Refuse a batch that holds a migration not declared overlap-safe
    /// (<see cref="OverlapSafeMigrator"/>).</param>
    internal static NocturneDbContext CreateMigratorContext(
        NpgsqlDataSource dataSource,
        TenantConnectionInterceptor interceptor,
        ILogger logger,
        string? ceiling = null,
        LockRetry? lockRetry = null,
        bool requireOverlapSafe = false)
    {
        var optionsBuilder = new DbContextOptionsBuilder<NocturneDbContext>();

        // A migration can include long-running DDL — e.g. building an index on a
        // multi-million-row table — that exceeds Npgsql's default 30s command timeout.
        // A timed-out migration command surfaces as a transient failure and crashes
        // startup; under `restart: unless-stopped` the next boot re-runs the migration
        // from scratch, so the build is killed and restarted forever — an unbreakable
        // crash loop. Give migration DDL ample time to complete.
        optionsBuilder.UseNpgsql(
            dataSource,
            npgsql => npgsql
                .CommandTimeout((int)TimeSpan.FromHours(1).TotalSeconds)
                .UseNocturneMigrations());
        optionsBuilder.AddInterceptors(interceptor);
        optionsBuilder.LogLocksOutOfOrder(logger);
        if (lockRetry is not null)
        {
            optionsBuilder.AddInterceptors(new LockTimeoutTransactionInterceptor(lockRetry));
        }

        optionsBuilder.ReplaceService<IMigrationsAssembly, CeilingMigrationsAssembly>();
        if (requireOverlapSafe)
        {
            optionsBuilder.ReplaceService<IMigrator, OverlapSafeMigrator>();
        }

        ((IDbContextOptionsBuilderInfrastructure)optionsBuilder).AddOrUpdateExtension(new MigrationCeiling(ceiling));

        var context = new NocturneDbContext(optionsBuilder.Options);

        // Survives the open/close churn EF does around every suppressTransaction boundary:
        // the DbConnection instance is stable for the context's lifetime, only its physical
        // connector is returned to the pool and retaken.
        if (context.Database.GetDbConnection() is NpgsqlConnection npgsql)
        {
            npgsql.Notice += (_, args) =>
                logger.LogInformation("Migration notice: {Notice}", args.Notice.MessageText);
        }

        return context;
    }

    /// <summary>
    /// Runs EF Core migrations against the database using a dedicated migrator
    /// connection string. Builds a throwaway NpgsqlDataSource + DbContextOptions
    /// so the migrator DbContext is never registered in the main DI container
    /// and cannot be accidentally resolved at request time.
    ///
    /// The runtime connection interceptor is attached so the role-attribute
    /// guard runs on the migrator connection too.
    /// </summary>
    /// <returns>The applied migrations newer than this build (<see cref="UnknownMigrations.Ahead"/>).</returns>
    public static Task<IReadOnlyList<string>> RunMigrationsAsync(
        string migratorConnectionString,
        ILogger logger,
        TenantConnectionInterceptor interceptor,
        CancellationToken cancellationToken = default) =>
        RunMigrationsAsync(
            migratorConnectionString, logger, interceptor, refuseAhead: false, lockRetry: null, cancellationToken: cancellationToken);

    /// <inheritdoc cref="RunMigrationsAsync(string, ILogger, TenantConnectionInterceptor, CancellationToken)"/>
    /// <param name="migratorConnectionString">Connection string for the schema-owning migrator role.</param>
    /// <param name="logger">Logger for progress and diagnostics.</param>
    /// <param name="interceptor">The runtime interceptor, whose role-attribute check then runs on the migrator connection too.</param>
    /// <param name="refuseAhead">Refuse, applying nothing, a database that holds migrations newer than
    /// this build.</param>
    /// <param name="lockRetry">The lock timeout of each migration transaction and how often a batch that
    /// hit it is tried again, or null to wait for locks without a limit. A retried batch starts from the
    /// history, so the batches before it stay applied.</param>
    /// <param name="requireOverlapSafe">Refuse, applying nothing, when a pending migration is not
    /// declared overlap-safe. Checked before the first batch, and again by each batch inside EF's
    /// migration lock (<see cref="OverlapSafeMigrator"/>), so a migration that became pending since the
    /// operator read the plan is refused too.</param>
    /// <exception cref="InvalidOperationException">The database is ahead of the build and
    /// <paramref name="refuseAhead"/> is set, a batch ran out of lock attempts, or a pending migration is
    /// not declared overlap-safe and <paramref name="requireOverlapSafe"/> is set.</exception>
    /// <param name="cancellationToken">Stops the migrations.</param>
    public static Task<IReadOnlyList<string>> RunMigrationsAsync(
        string migratorConnectionString,
        ILogger logger,
        TenantConnectionInterceptor interceptor,
        bool refuseAhead,
        LockRetry? lockRetry,
        bool requireOverlapSafe = false,
        CancellationToken cancellationToken = default) =>
        WithMigratorAsync(migratorConnectionString, logger, async dataSource =>
        {
            logger.LogInformation("Running PostgreSQL database migrations under migrator role...");

            IReadOnlyList<string> ahead;
            using (var context = CreateMigratorContext(dataSource, interceptor, logger))
            {
                ahead = await AheadOfBuildAsync(context, logger, cancellationToken);
            }

            if (ahead.Count > 0 && refuseAhead)
            {
                throw new InvalidOperationException(
                    $"The database holds {ahead.Count} migration(s) newer than this build ({Range(ahead)}): " +
                    "a newer build migrated it. Run that build's `migrate`, not this one's. Nothing was changed.");
            }

            async Task<bool> ApplyPendingAsync(CancellationToken ct)
            {
                List<string> pending;
                using (var context = CreateMigratorContext(dataSource, interceptor, logger))
                {
                    pending = await PendingMigrationsAsync(context, ct);
                    if (requireOverlapSafe)
                    {
                        var migrations = context.GetService<IMigrationsAssembly>().Migrations;
                        var refused = pending.Where(id => !MigrationPlan.IsDeclaredSafe(migrations[id])).ToList();
                        if (refused.Count > 0)
                        {
                            throw new InvalidOperationException(
                                $"--require-overlap-safe: {refused.Count} pending migration(s) are not declared overlap-safe " +
                                $"({string.Join(", ", refused)}). Stop the previous version, then run `migrate` without the option. " +
                                "Nothing was changed.");
                        }
                    }
                }

                foreach (var ceiling in MigrationCeilings(pending))
                {
                    using var context = CreateMigratorContext(
                        dataSource, interceptor, logger, ceiling, lockRetry, requireOverlapSafe);
                    await context.Database.MigrateAsync(ct);
                }

                return true;
            }

            if (lockRetry is null)
            {
                await ApplyPendingAsync(cancellationToken);
            }
            else
            {
                await lockRetry.RunAsync(ApplyPendingAsync, "The migrations", logger, cancellationToken);
            }

            logger.LogInformation("PostgreSQL database migrations completed");
            return ahead;
        }, cancellationToken);

    /// <summary>
    /// Refuses a database that lacks any migration this build knows, and applies nothing. For an
    /// instance whose migrations run as their own step (<see cref="StartupMigrations.Verify"/>): it
    /// must not start on a schema older than its code.
    /// </summary>
    /// <returns>The applied migrations newer than this build (<see cref="UnknownMigrations.Ahead"/>).</returns>
    /// <exception cref="InvalidOperationException">A migration is pending, or the database predates
    /// the baseline.</exception>
    public static Task<IReadOnlyList<string>> VerifyMigratedAsync(
        string migratorConnectionString,
        ILogger logger,
        TenantConnectionInterceptor interceptor,
        CancellationToken cancellationToken = default) =>
        WithMigratorAsync(migratorConnectionString, logger, async dataSource =>
        {
            using var context = CreateMigratorContext(dataSource, interceptor, logger);
            var pending = await PendingMigrationsAsync(context, cancellationToken);
            if (pending.Count > 0)
            {
                throw new InvalidOperationException(
                    $"PostgreSql:StartupMigrations is {StartupMigrations.Verify}, and the database lacks " +
                    $"{pending.Count} migration(s) this build needs " +
                    $"({Range(pending)}). " +
                    "Run this build's `migrate` command against the database first, then start it. " +
                    "Nothing was changed.");
            }

            logger.LogInformation(
                "The database has every migration this build knows; startup applies none (PostgreSql:StartupMigrations={Mode})",
                StartupMigrations.Verify);
            return await AheadOfBuildAsync(context, logger, cancellationToken);
        }, cancellationToken);

    /// <summary>
    /// The migrations the database's history holds and this build does not, after the baseline. Ids
    /// before the baseline are the migrations it replaced, which a database migrated before the squash
    /// still lists.
    /// </summary>
    internal static async Task<UnknownMigrations> UnknownAppliedMigrationsAsync(
        DbContext context, CancellationToken cancellationToken)
    {
        var known = context.GetService<IMigrationsAssembly>().Migrations.Keys.ToHashSet(StringComparer.Ordinal);
        var baseline = known.Min(StringComparer.Ordinal);
        var newest = known.Max(StringComparer.Ordinal);
        var unknown = (await context.Database.GetAppliedMigrationsAsync(cancellationToken))
            .Where(id => string.CompareOrdinal(id, baseline) > 0 && !known.Contains(id))
            .Order(StringComparer.Ordinal)
            .ToList();
        return new UnknownMigrations(
            Ahead: unknown.Where(id => string.CompareOrdinal(id, newest) > 0).ToList(),
            Removed: unknown.Where(id => string.CompareOrdinal(id, newest) < 0).ToList());
    }

    /// <summary>
    /// The applied migrations newer than this build, after a warning that names those older than its
    /// newest it does not have, which are not a reason to leave the database to another build.
    /// </summary>
    private static async Task<IReadOnlyList<string>> AheadOfBuildAsync(
        DbContext context, ILogger logger, CancellationToken cancellationToken)
    {
        var unknown = await UnknownAppliedMigrationsAsync(context, cancellationToken);
        if (unknown.Removed.Count > 0)
        {
            logger.LogWarning(
                "The database holds {Count} migration(s) older than this build's newest that it does not have ({Ids}). " +
                "They ran here and were then removed, folded into another migration or regenerated; this build " +
                "carries on and brings the database up to itself. If they came from a branch build, check that " +
                "this build's migrations cover what they changed.",
                unknown.Removed.Count, string.Join(", ", unknown.Removed));
        }

        return unknown.Ahead;
    }

    /// <summary>One migration id, or the first and last of several.</summary>
    public static string Range(IReadOnlyList<string> ids) =>
        ids.Count == 1 ? ids[0] : $"{ids[0]} to {ids[^1]}";

    /// <summary>
    /// The migrations the database lacks and how each is declared (<see cref="MigrationPlan"/>), for
    /// an operator choosing between starting the new version beside the old one and stopping the old
    /// one first. Reads only; applies nothing.
    /// </summary>
    /// <exception cref="InvalidOperationException">The database predates the baseline.</exception>
    public static Task<MigrationPlan> ReadMigrationPlanAsync(
        string migratorConnectionString,
        ILogger logger,
        TenantConnectionInterceptor interceptor,
        CancellationToken cancellationToken = default) =>
        WithMigratorAsync(migratorConnectionString, logger, async dataSource =>
        {
            using var context = CreateMigratorContext(dataSource, interceptor, logger);
            var pending = await PendingMigrationsAsync(context, cancellationToken);
            var lastApplied = (await context.Database.GetAppliedMigrationsAsync(cancellationToken))
                .Max(StringComparer.Ordinal);
            var unknown = await UnknownAppliedMigrationsAsync(context, cancellationToken);
            return MigrationPlan.Of(lastApplied, pending, unknown, context.GetService<IMigrationsAssembly>().Migrations);
        }, cancellationToken);

    /// <summary>
    /// The pending migrations of <paramref name="context"/>, after
    /// <see cref="EnsureReachesBaselineAsync"/> has accepted its database.
    /// </summary>
    internal static async Task<List<string>> PendingMigrationsAsync(DbContext context, CancellationToken cancellationToken)
    {
        await EnsureReachesBaselineAsync(context, cancellationToken);
        return (await context.Database.GetPendingMigrationsAsync(cancellationToken)).ToList();
    }

    /// <summary>
    /// Runs <paramref name="work"/> on a throwaway data source for the migrator role once the
    /// database accepts connections, and turns a missing role or database into the setup step that
    /// fixes it.
    /// </summary>
    internal static async Task<T> WithMigratorAsync<T>(
        string migratorConnectionString,
        ILogger logger,
        Func<NpgsqlDataSource, Task<T>> work,
        CancellationToken cancellationToken)
    {
        NpgsqlDataSource? dataSource = null;
        try
        {
            dataSource = new NpgsqlDataSourceBuilder(migratorConnectionString).Build();

            // On a cold start (e.g. `docker compose up -d` with a fresh volume) the
            // database container may not be accepting TCP connections yet when the
            // API starts — the Compose dependency only waits for the container to
            // start, not for Postgres to finish initializing. Wait for the database
            // to become connectable first. Only transient connection
            // failures are retried; server-side errors (auth/role/missing-db) fall
            // through to the diagnostic handlers below on the first attempt.
            await WaitForConnectableAsync(
                async ct =>
                {
                    await using var probe = dataSource.CreateConnection();
                    await probe.OpenAsync(ct);
                },
                IsTransientConnectionFailure,
                maxAttempts: 30,
                retryDelay: TimeSpan.FromSeconds(2),
                logger,
                cancellationToken);

            return await work(dataSource);
        }
        catch (PostgresException ex) when (
            ex.SqlState is "28000" or "28P01" ||
            (ex.Message.Contains("role \"") && ex.Message.Contains("does not exist")))
        {
            var csb = new NpgsqlConnectionStringBuilder(migratorConnectionString);
            throw new InvalidOperationException(
                $"""
                The PostgreSQL role '{csb.Username}' does not exist in database '{csb.Database}'.
                Nocturne requires two separate non-privileged roles, by default nocturne_migrator
                and nocturne_app. Create them by running docs/postgres/bootstrap-roles.sql
                against your database as a superuser, then restart Nocturne. If your connection
                strings name other roles, use those names in the script.

                For Aspire and self-hosted docker-compose deployments this is done
                automatically via the Postgres container's init script. For bring-your-own
                PostgreSQL deployments (managed PostgreSQL, existing shared instances) you
                must run bootstrap-roles.sql once per database.
                """, ex);
        }
        catch (PostgresException ex) when (ex.SqlState is "3D000")
        {
            var csb = new NpgsqlConnectionStringBuilder(migratorConnectionString);
            throw new InvalidOperationException(
                $"Database '{csb.Database}' does not exist. Create it as a superuser " +
                "(`CREATE DATABASE ...`), then run docs/postgres/bootstrap-roles.sql against it.",
                ex);
        }
        finally
        {
            if (dataSource is not null)
            {
                await dataSource.DisposeAsync();
            }
        }
    }

    /// <summary>
    /// Refuses a database whose history stops short of the <see cref="MigrationBaselineAttribute"/>
    /// migration, with the release to upgrade through first.
    /// <para>
    /// EF applies every migration whose id the history lacks, so it would run the baseline over the
    /// schema that database already has and fail on the first <c>CREATE</c>, on every start. The
    /// migrations that would have carried it up to the baseline are no longer in the assembly.
    /// </para>
    /// </summary>
    /// <exception cref="InvalidOperationException">The database predates the baseline.</exception>
    internal static async Task EnsureReachesBaselineAsync(DbContext context, CancellationToken cancellationToken)
    {
        var (baselineId, baseline) = context.GetService<IMigrationsAssembly>().Migrations
            .MinBy(migration => migration.Key, StringComparer.Ordinal);
        if (baseline.GetCustomAttribute<MigrationBaselineAttribute>() is not { } marker)
        {
            return;
        }

        var applied = (await context.Database.GetAppliedMigrationsAsync(cancellationToken)).ToList();
        if (applied.Count == 0 || applied.Contains(baselineId))
        {
            return;
        }

        var last = applied.Max(StringComparer.Ordinal)!;
        if (string.CompareOrdinal(last, baselineId) > 0)
        {
            throw new InvalidOperationException(
                $"This database was migrated by a newer Nocturne release (its last migration is {last}). " +
                "Downgrading is not supported: run that release or a later one.");
        }

        // Image tags drop the release's leading "v".
        throw new InvalidOperationException(
            $"This database was last migrated by a Nocturne release older than {marker.Release} " +
            $"(its last migration is {last}). This release upgrades only from {marker.Release} or later. " +
            $"Run {marker.Release} (image tag {marker.Release.TrimStart('v')}) against this database once " +
            "so that it applies its migrations, then start this release. Nothing was changed.");
    }

    /// <summary>
    /// The ceiling of each <see cref="MigrationsPerCall"/> call over <paramref name="pending"/>. The
    /// last is null, so the final call sees every migration, and an empty list still gets that one
    /// call.
    /// </summary>
    internal static IEnumerable<string?> MigrationCeilings(IReadOnlyList<string> pending)
    {
        for (var last = MigrationsPerCall - 1; last < pending.Count - 1; last += MigrationsPerCall)
        {
            yield return pending[last];
        }

        yield return null;
    }

    /// <summary>
    /// Reconciles the per-category public-share RLS policy on every tenant-scoped table to
    /// match the C# category map. Runs under the migrator role right after migrations so the
    /// live policies are always derived from <see cref="ShareDataCategories"/> — adding a
    /// tenant-scoped entity makes its policy appear on the next startup, and a table with no
    /// governing scope is hidden from shares (fail-safe). A changed category mapping is applied
    /// without a hand-written migration.
    /// <para>
    /// Only a table whose policy differs from the one this build makes is changed: dropping and
    /// creating a policy takes an <c>ACCESS EXCLUSIVE</c> lock on the table, which would queue every
    /// read of a version still serving behind any long transaction on it. Each policy this creates
    /// carries a comment (<see cref="ShareRlsPolicy.Stamp"/>) naming the SQL it came from and the
    /// expression PostgreSQL stored; a table matches when the comment names this build's SQL and the
    /// stored expression, row level security is enabled and forced, and the policy is the restrictive
    /// SELECT policy for every role. A policy changed by hand, or made by a build that wrote no comment,
    /// does not match and is made again. The comparison reads only the catalog, and reads the stored
    /// expression as <c>polqual::text</c>, the node tree PostgreSQL keeps, rather than the text
    /// <c>pg_get_expr</c> decompiles from it, whose spelling a PostgreSQL release may change.
    /// </para>
    /// </summary>
    /// <param name="migratorConnectionString">Connection string for the schema-owning migrator role.</param>
    /// <param name="logger">Logger for progress and diagnostics.</param>
    /// <param name="cancellationToken">Stops the reconcile.</param>
    /// <returns>The number of tables whose policy was made again.</returns>
    public static Task<int> ReconcileShareRlsPoliciesAsync(
        string migratorConnectionString,
        ILogger logger,
        CancellationToken cancellationToken = default) =>
        ReconcileShareRlsPoliciesAsync(migratorConnectionString, logger, LockRetry.BesideServing, cancellationToken);

    /// <inheritdoc cref="ReconcileShareRlsPoliciesAsync(string, ILogger, CancellationToken)"/>
    /// <param name="migratorConnectionString">Connection string for the schema-owning migrator role.</param>
    /// <param name="logger">Logger for progress and diagnostics.</param>
    /// <param name="lockRetry">The lock timeout of each table's change, and how often it is tried.</param>
    /// <exception cref="InvalidOperationException">A table's lock could not be taken in
    /// <paramref name="lockRetry"/>'s attempts.</exception>
    /// <param name="cancellationToken">Stops the reconcile.</param>
    internal static async Task<int> ReconcileShareRlsPoliciesAsync(
        string migratorConnectionString,
        ILogger logger,
        LockRetry lockRetry,
        CancellationToken cancellationToken)
    {
        await using var dataSource = new NpgsqlDataSourceBuilder(migratorConnectionString).Build();

        // Resolve tenant-scoped table names from the EF model (built offline, no connection).
        var optionsBuilder = new DbContextOptionsBuilder<NocturneDbContext>();
        optionsBuilder.UseNpgsql(dataSource).LogLocksOutOfOrder(logger);
        using var context = new NocturneDbContext(optionsBuilder.Options);
        var tables = ShareRlsPolicy.TenantScopedTableNames(context.Model);

        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        var live = await ReadSharePoliciesAsync(connection, tables, cancellationToken);

        var changed = 0;
        foreach (var table in tables)
        {
            var sql = SharePolicySqlFor(table);
            if (live.TryGetValue(table, out var state) && state.Matches(sql))
            {
                continue;
            }

            await lockRetry.RunAsync(
                async ct =>
                {
                    // One transaction per table, so the "RLS enabled, no restrictive policy" state is
                    // never observable to a concurrent reader.
                    await using var transaction = await connection.BeginTransactionAsync(ct);
                    await using (var command = connection.CreateCommand())
                    {
                        command.Transaction = transaction;
                        command.CommandText = $"{lockRetry.SetLocalSql};\n{sql}";
                        await command.ExecuteNonQueryAsync(ct);
                    }

                    string storedExpression;
                    await using (var read = connection.CreateCommand())
                    {
                        read.Transaction = transaction;
                        read.CommandText = """
                            SELECT polqual::text FROM pg_policy
                            WHERE polrelid = to_regclass('public.' || @table) AND polname = @policy
                            """;
                        read.Parameters.AddWithValue("table", table);
                        read.Parameters.AddWithValue("policy", ShareRlsPolicy.PolicyName);
                        storedExpression = (string)(await read.ExecuteScalarAsync(ct))!;
                    }

                    await using (var comment = connection.CreateCommand())
                    {
                        comment.Transaction = transaction;
                        comment.CommandText =
                            $"COMMENT ON POLICY {ShareRlsPolicy.PolicyName} ON {table} IS '{ShareRlsPolicy.Stamp(sql, storedExpression)}'";
                        await comment.ExecuteNonQueryAsync(ct);
                    }

                    await transaction.CommitAsync(ct);
                    return true;
                },
                $"The share policy of {table}",
                logger,
                cancellationToken);
            changed++;
        }

        logger.LogInformation(
            "Share RLS policy '{Policy}': made again on {Changed} of {Count} tenant-scoped tables, the rest already matched.",
            ShareRlsPolicy.PolicyName, changed, tables.Count);
        return changed;
    }

    /// <summary>The policy SQL this build makes for <paramref name="table"/>, from <see cref="ShareDataCategories"/>.</summary>
    internal static string SharePolicySqlFor(string table)
    {
        var parent = ShareDataCategories.ParentRecencyFor(table);
        return ShareRlsPolicy.BuildPolicySql(
            table,
            ShareDataCategories.GoverningScopeFor(table),
            ShareDataCategories.RecencyColumnFor(table),
            ShareDataCategories.SpanEndColumnFor(table),
            ShareDataCategories.RecencyIsUnixMillis(table),
            parent,
            parent is null ? null : ShareDataCategories.RecencyColumnFor(parent.Table),
            parent is null ? null : ShareDataCategories.SpanEndColumnFor(parent.Table),
            ShareDataCategories.OpenSpanBoundFor(table),
            ShareDataCategories.SpanEarlyEndColumnFor(table),
            ShareDataCategories.SharedRowsFor(table));
    }

    /// <summary>A table's share policy as the catalog holds it.</summary>
    private sealed record LiveSharePolicy(
        bool RlsEnabled, bool RlsForced, bool IsRestrictiveSelectForAll, string? Expression, string? Comment)
    {
        public bool Matches(string sql) =>
            RlsEnabled && RlsForced && IsRestrictiveSelectForAll && Expression is not null
            && Comment == ShareRlsPolicy.Stamp(sql, Expression);
    }

    private static async Task<Dictionary<string, LiveSharePolicy>> ReadSharePoliciesAsync(
        NpgsqlConnection connection, IReadOnlyList<string> tables, CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT c.relname::text,
                   c.relrowsecurity,
                   c.relforcerowsecurity,
                   coalesce(NOT p.polpermissive AND p.polcmd = 'r' AND p.polroles = '{0}'::oid[] AND p.polwithcheck IS NULL, false),
                   p.polqual::text,
                   obj_description(p.oid, 'pg_policy')
            FROM pg_class c
            JOIN pg_namespace n ON n.oid = c.relnamespace AND n.nspname = 'public'
            LEFT JOIN pg_policy p ON p.polrelid = c.oid AND p.polname = @policy
            WHERE c.relkind IN ('r', 'p') AND c.relname = ANY(@tables)
            """;
        command.Parameters.AddWithValue("policy", ShareRlsPolicy.PolicyName);
        command.Parameters.AddWithValue("tables", tables.ToArray());

        var live = new Dictionary<string, LiveSharePolicy>(StringComparer.Ordinal);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            live[reader.GetString(0)] = new LiveSharePolicy(
                reader.GetBoolean(1),
                reader.GetBoolean(2),
                reader.GetBoolean(3),
                reader.IsDBNull(4) ? null : reader.GetString(4),
                reader.IsDBNull(5) ? null : reader.GetString(5));
        }

        return live;
    }

    /// <summary>
    /// Applies <see cref="TenantTableStorageParameters"/> to every tenant-scoped table (the
    /// rationale lives there). Runs under the migrator role right after migrations, like
    /// <see cref="ReconcileShareRlsPoliciesAsync(string, ILogger, CancellationToken)"/>, and derives the table set from the EF model so
    /// a new tenant-scoped entity is covered on its first startup. Only tables whose stored value
    /// is absent or above the ceiling are altered, so a steady-state startup issues no DDL. A table
    /// whose lock cannot be taken within the statement's <c>lock_timeout</c> is skipped with a
    /// warning and picked up on the next start or <c>migrate</c> run.
    /// </summary>
    /// <param name="migratorConnectionString">Connection string for the schema-owning migrator role.</param>
    /// <param name="logger">Logger for progress and diagnostics.</param>
    /// <param name="cancellationToken">Stops the reconcile.</param>
    /// <returns>The tables altered, and the tables skipped because their lock was held.</returns>
    public static async Task<StorageParameterReconciliation> ReconcileTenantTableStorageParametersAsync(
        string migratorConnectionString,
        ILogger logger,
        CancellationToken cancellationToken = default)
    {
        await using var dataSource = new NpgsqlDataSourceBuilder(migratorConnectionString).Build();

        var optionsBuilder = new DbContextOptionsBuilder<NocturneDbContext>();
        optionsBuilder.UseNpgsql(dataSource).LogLocksOutOfOrder(logger);
        using var context = new NocturneDbContext(optionsBuilder.Options);
        var tables = ShareRlsPolicy.TenantScopedTableNames(context.Model);

        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);

        var drifted = new List<(string Table, List<TenantTableStorageParameters.Parameter> Parameters)>();
        await using (var query = connection.CreateCommand())
        {
            query.CommandText = TenantTableStorageParameters.DriftQuerySql;
            query.Parameters.AddWithValue(tables.ToArray());
            query.Parameters.AddWithValue(TenantTableStorageParameters.All.Select(p => p.Name).ToArray());
            query.Parameters.AddWithValue(TenantTableStorageParameters.All.Select(p => p.Ceiling).ToArray());
            await using var reader = await query.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                var names = reader.GetFieldValue<string[]>(1);
                drifted.Add((
                    reader.GetString(0),
                    TenantTableStorageParameters.All.Where(p => names.Contains(p.Name)).ToList()));
            }
        }

        var altered = 0;
        var skipped = 0;
        foreach (var (table, parameters) in drifted)
        {
            await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
            try
            {
                await using var command = connection.CreateCommand();
                command.Transaction = transaction;
                command.CommandText = TenantTableStorageParameters.BuildSetSql(table, parameters);
                await command.ExecuteNonQueryAsync(cancellationToken);
                await transaction.CommitAsync(cancellationToken);
                altered++;
            }
            catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.LockNotAvailable)
            {
                await transaction.RollbackAsync(cancellationToken);
                skipped++;
                logger.LogWarning(
                    "Skipped setting {Parameters} on {Table}: {Message}. It is retried on the next start or `migrate` run.",
                    string.Join(", ", parameters.Select(p => p.Name)), table, ex.MessageText);
            }
        }

        if (altered > 0)
        {
            logger.LogInformation("Pinned storage parameters on {Count} tenant-scoped tables.", altered);
        }

        return new StorageParameterReconciliation(altered, skipped);
    }

    /// <summary>What <see cref="ReconcileTenantTableStorageParametersAsync"/> did.</summary>
    /// <param name="Altered">Tables whose storage parameters were set.</param>
    /// <param name="Skipped">Tables left as they were because another session held their lock.</param>
    public sealed record StorageParameterReconciliation(int Altered, int Skipped);

    /// <summary>
    /// Checks every membership row against its reasons under the migrator role, after migrations, and
    /// logs what it changed: first it recomputes the rows due at <paramref name="now"/>
    /// (<see cref="MembershipReasons.RecomputeDueAsync"/>), then it aligns every row with its reasons
    /// (<see cref="MembershipReasons.ReconcileAsync"/>), then it brings every team reason into line with
    /// the team's rows (<see cref="TeamReasonChanges.SyncAllAsync"/>). It never throws: a crash at startup
    /// leaves a self-hosted instance no way out, and a membership it could not check is checked again on
    /// the next start or <c>migrate</c> run.
    /// </summary>
    /// <param name="migratorConnectionString">Connection string for the schema-owning migrator role.</param>
    /// <param name="now">The instant the reasons in force are taken at.</param>
    /// <param name="applyTeamReasons">
    /// Stages and saves the team reasons a membership changes, on its unit, with what a member whose
    /// membership ends or narrows made stopped or capped. The check runs before the app serves, so no
    /// session is cached to evict.
    /// </param>
    /// <param name="logger">Logger for what the check changed.</param>
    /// <param name="cancellationToken">Stops the check.</param>
    /// <returns>False when a membership could not be checked or aligned.</returns>
    public static async Task<bool> ReconcileMembershipReasonsAsync(
        string migratorConnectionString,
        DateTime now,
        Func<DbUnitOfWork, TeamReasonChanges, CancellationToken, Task> applyTeamReasons,
        ILogger logger,
        CancellationToken cancellationToken = default)
    {
        try
        {
            await using var dataSource = new NpgsqlDataSourceBuilder(migratorConnectionString).Build();
            var optionsBuilder = new DbContextOptionsBuilder<NocturneDbContext>();
            optionsBuilder.UseNpgsql(dataSource).LogLocksOutOfOrder(logger);
            NocturneDbContext Open() => new(optionsBuilder.Options);

            var sweep = await MembershipReasons.RecomputeDueAsync(
                _ => ValueTask.FromResult(Open()), (_, _) => ValueTask.FromResult(Open()), now, logger, cancellationToken);
            if (sweep.Recomputed > 0)
                logger.LogInformation("Recomputed {Count} memberships whose reasons had lapsed.", sweep.Recomputed);

            var result = await MembershipReasons.ReconcileAsync(Open, now, logger, cancellationToken);
            if (result.Adopted > 0)
                logger.LogInformation("Gave {Count} memberships with no reason their direct reason.", result.Adopted);
            if (result.Resynced.Count > 0)
                logger.LogWarning(
                    "Re-synced the direct reason of {Count} memberships from their rows, which did not match it: {MemberIds}",
                    result.Resynced.Count, result.Resynced);
            if (result.Reprojected.Count > 0)
                logger.LogWarning(
                    "Re-projected {Count} memberships that hold a reason of another kind from their reasons, which their rows did not match: {MemberIds}",
                    result.Reprojected.Count, result.Reprojected);
            if (result.Failed > 0)
                logger.LogWarning(
                    "Could not align {Count} memberships with their reasons; they are checked again on the next start or `migrate` run.",
                    result.Failed);

            var (synced, failed) = await TeamReasonChanges.SyncAllAsync(Open, applyTeamReasons, now, logger, cancellationToken);
            if (synced > 0)
                logger.LogInformation("Brought the team reasons of {Count} memberships into line with the team's rows.", synced);
            if (failed > 0)
                logger.LogWarning(
                    "Could not bring the team reasons of {Count} memberships into line; they are checked again on the next start or `migrate` run.",
                    failed);

            return result.Failed == 0 && failed == 0;
        }
        catch (Exception ex) when (CallerCancellation.IsNot(ex, cancellationToken))
        {
            logger.LogError(ex, "Could not check memberships against their reasons; the check runs again on the next start or `migrate` run.");
            return false;
        }
    }

    /// <summary>
    /// Ends as Interrupted each live connector cursor reset an older version stored at least
    /// <paramref name="olderThan"/> ago. That version ran a reset on an in-process task that died with
    /// the process, and stored no request, so nothing can run it again. A reset with a request, and a re-import, is the
    /// job ledger's to resume, and is left alone whichever process runs it.
    /// </summary>
    public static async Task MarkInterruptedResetJobsAsync(
        string migratorConnectionString,
        TimeSpan olderThan,
        ILogger logger,
        CancellationToken cancellationToken = default)
    {
        await using var dataSource = new NpgsqlDataSourceBuilder(migratorConnectionString).Build();
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);

        await using var command = connection.CreateCommand();
        command.CommandText =
            """
            UPDATE connector_reset_jobs
            SET state = @interrupted, completed_at = now(), error_message = @message
            WHERE request_json IS NULL
              AND recorrection_json IS NULL
              AND state = ANY(@liveStates)
              AND coalesce(started_at, created_at) <= now() - @olderThan
            """;
        command.Parameters.AddWithValue("interrupted", nameof(ConnectorResetJobState.Interrupted));
        command.Parameters.AddWithValue("message", ConnectorResetJobStates.InterruptedMessage);
        command.Parameters.AddWithValue("liveStates", ConnectorResetJobStates.LiveNames.ToArray());
        command.Parameters.AddWithValue("olderThan", olderThan);
        var total = await command.ExecuteNonQueryAsync(cancellationToken);

        if (total > 0)
            logger.LogWarning("Marked {Count} orphaned connector reset jobs as Interrupted", total);
    }

    /// <summary>
    /// Repeatedly invokes <paramref name="probe"/> until it succeeds or the
    /// attempt budget is exhausted. Exceptions matching <paramref name="isTransient"/>
    /// are retried after <paramref name="retryDelay"/>; all others propagate
    /// immediately. Returns the number of attempts made on success.
    /// </summary>
    internal static async Task<int> WaitForConnectableAsync(
        Func<CancellationToken, Task> probe,
        Func<Exception, bool> isTransient,
        int maxAttempts,
        TimeSpan retryDelay,
        ILogger logger,
        CancellationToken cancellationToken = default)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                await probe(cancellationToken);
                if (attempt > 1)
                    logger.LogInformation(
                        "Database became reachable after {Attempts} attempt(s).", attempt);
                return attempt;
            }
            catch (Exception ex) when (attempt < maxAttempts && isTransient(ex))
            {
                logger.LogWarning(
                    "Database not reachable yet (attempt {Attempt}/{Max}): {Message}. Retrying in {Delay}s...",
                    attempt, maxAttempts, ex.Message, retryDelay.TotalSeconds);
                await Task.Delay(retryDelay, cancellationToken);
            }
        }
    }

    /// <summary>
    /// True for failures worth retrying on startup: connection-level ones
    /// (refused/timeout/reset) mean the database is not yet reachable, and the
    /// 57P0x class means the server is up but not ready to serve — still
    /// starting up (crash recovery after an unclean shutdown) or shutting down;
    /// both clear within seconds. Every other <see cref="PostgresException"/>
    /// is the server answering and rejecting the request (bad auth, missing
    /// role/db): retrying cannot fix it, so it propagates for the caller's
    /// diagnostic handlers instead of looping.
    /// </summary>
    internal static bool IsTransientConnectionFailure(Exception ex) => ex switch
    {
        PostgresException { SqlState: PostgresErrorCodes.AdminShutdown or PostgresErrorCodes.CrashShutdown or PostgresErrorCodes.CannotConnectNow } => true,
        PostgresException => false,
        NpgsqlException => true,
        System.Net.Sockets.SocketException => true,
        TimeoutException => true,
        _ => false,
    };

    /// <summary>
    /// Validates runtime database configuration after migrations have run and
    /// the app DbContext is registered. Runs the RLS self-check under the app
    /// role and checks that only <see cref="NocturneDbContext"/>, through
    /// <see cref="TenantConnectionInterceptor"/>, opens the context pool
    /// (<see cref="VerifyContextPoolIsolation"/>, <see cref="VerifyContextInterceptor"/>).
    /// </summary>
    public static async Task ValidateDatabaseConfigurationAsync(
        this IServiceProvider serviceProvider,
        string migratorConnectionString,
        CancellationToken cancellationToken = default)
    {
        var contexts = serviceProvider.GetRequiredService<ContextDataSource>().Source;
        VerifyContextPoolIsolation(contexts, serviceProvider.GetRequiredService<NpgsqlDataSource>());

        await using var context = await serviceProvider
            .GetRequiredService<INocturneDbContextFactory>()
            .CreatePlatformAsync(cancellationToken);
        VerifyContextInterceptor(context.GetService<IDbContextOptions>(), contexts);
        var logger = serviceProvider.GetRequiredService<ILogger<NocturneDbContext>>();

        await context.Database.OpenConnectionAsync(cancellationToken);
        await VerifyRlsAsync(
            context.Database.GetDbConnection(),
            ShareRlsPolicy.TenantScopedTableNames(context.Model),
            MigratorRole(migratorConnectionString),
            logger,
            cancellationToken);
    }

    /// <summary>
    /// Validates that the migrator and app connection strings reference
    /// different PostgreSQL users. Throws on startup if they're the same --
    /// that defeats the entire role separation model. Call this BEFORE
    /// RunMigrationsAsync during Program.cs startup.
    /// </summary>
    public static void ValidateRoleSeparation(
        string appConnectionString,
        string migratorConnectionString)
    {
        var appCsb = new NpgsqlConnectionStringBuilder(appConnectionString);
        var migratorCsb = new NpgsqlConnectionStringBuilder(migratorConnectionString);

        if (string.Equals(appCsb.Username, migratorCsb.Username, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException(
                $"ConnectionStrings:NocturneDb and ConnectionStrings:NocturneDbMigrator must use " +
                $"different PostgreSQL users. Both are configured to use '{appCsb.Username}'.");
        }
    }

    /// <summary>
    /// The PostgreSQL role that owns the schema: the username of the migrator connection string, which
    /// a deployment may name as its database requires.
    /// </summary>
    public static string MigratorRole(string migratorConnectionString) =>
        new NpgsqlConnectionStringBuilder(migratorConnectionString).Username is { Length: > 0 } role
            ? role
            : throw new InvalidOperationException(
                "The migrator connection string names no Username. It must name the role that owns the schema.");

    /// <summary>
    /// Verifies that every supplied tenant-scoped table has Row Level Security
    /// enabled, forced, at least one policy, and the share-category policy
    /// <see cref="ShareRlsPolicy.PolicyName"/> by name. Also checks table ownership and
    /// default privileges, and warns if the connected database user is a superuser
    /// or has BYPASSRLS.
    ///
    /// Naming the share policy is what makes a partial reconcile visible: every
    /// tenant-scoped table carries <c>tenant_isolation</c> from its migration, so a
    /// table the reconciler skipped still has a non-zero policy count.
    /// <see cref="ReconcileShareRlsPoliciesAsync(string, ILogger, CancellationToken)"/> applies that policy to every table in
    /// this same set immediately before this check runs, so the expectation is the
    /// reconciler's own output rather than a second list.
    ///
    /// Runs at API startup after migrations so accidentally adding a new
    /// tenant-scoped table without an accompanying RLS migration fails loud
    /// instead of silently leaking PHI across tenants. Also called directly by
    /// the RLS migration smoke test against a freshly-migrated test database.
    ///
    /// PostgreSQL only -- queries pg_catalog views (pg_class, pg_policy,
    /// pg_namespace, pg_tables, pg_default_acl, pg_roles), so the supplied
    /// connection must be an NpgsqlConnection.
    ///
    /// Connection lifecycle is owned by the caller: the connection is opened
    /// if it isn't already, and is left open on return.
    /// </summary>
    /// <param name="connection">Open or closed DbConnection to run the checks against. Opened if needed and left open.</param>
    /// <param name="tenantScopedTables">Names of tables expected to have RLS configured — <see cref="ShareRlsPolicy.TenantScopedTableNames"/> in production.</param>
    /// <param name="migratorRole">The role that must own the tables and have the default privileges (<see cref="MigratorRole"/>).</param>
    /// <param name="logger">Logger for pass/warn/fail messages. Pass <see cref="Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance"/> to suppress.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    public static async Task VerifyRlsAsync(
        DbConnection connection,
        IEnumerable<string> tenantScopedTables,
        string migratorRole,
        ILogger logger,
        CancellationToken cancellationToken = default)
    {
        var tables = tenantScopedTables.ToArray();
        if (tables.Length == 0)
        {
            return;
        }

        if (connection.State != System.Data.ConnectionState.Open)
        {
            await connection.OpenAsync(cancellationToken);
        }

        // pg_class.relrowsecurity = ENABLE ROW LEVEL SECURITY
        // pg_class.relforcerowsecurity = FORCE ROW LEVEL SECURITY (applies to table owner too)
        // A table without a policy silently rejects all rows instead of filtering,
        // which is safer but still a bug worth catching.
        const string sql = """
            SELECT c.relname,
                   c.relrowsecurity,
                   c.relforcerowsecurity,
                   ARRAY(SELECT p.polname::text FROM pg_policy p WHERE p.polrelid = c.oid) AS policies
            FROM pg_class c
            JOIN pg_namespace n ON n.oid = c.relnamespace
            WHERE n.nspname = 'public'
              AND c.relkind = 'r'
              AND c.relname = ANY(@tables);
            """;

        var rows = new List<(string Table, bool RlsEnabled, bool RlsForced, string[] Policies)>();

        await using (var cmd = connection.CreateCommand())
        {
            cmd.CommandText = sql;
            var param = cmd.CreateParameter();
            param.ParameterName = "@tables";
            param.Value = tables;
            cmd.Parameters.Add(param);

            await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                rows.Add((
                    reader.GetString(0),
                    reader.GetBoolean(1),
                    reader.GetBoolean(2),
                    reader.GetFieldValue<string[]>(3)));
            }
        }

        var foundTables = rows.Select(r => r.Table).ToHashSet(StringComparer.Ordinal);
        var missing = tables.Where(t => !foundTables.Contains(t)).ToArray();
        var notEnabled = rows.Where(r => !r.RlsEnabled).Select(r => r.Table).ToArray();
        var notForced = rows.Where(r => r.RlsEnabled && !r.RlsForced).Select(r => r.Table).ToArray();
        var noPolicy = rows.Where(r => r.RlsEnabled && r.Policies.Length == 0).Select(r => r.Table).ToArray();
        var noSharePolicy = rows
            .Where(r => r.RlsEnabled && r.Policies.Length > 0 && !r.Policies.Contains(ShareRlsPolicy.PolicyName))
            .Select(r => r.Table)
            .ToArray();

        var problems = new List<string>();
        if (missing.Length > 0)
        {
            problems.Add($"tables not found in database: {string.Join(", ", missing)}");
        }
        if (notEnabled.Length > 0)
        {
            problems.Add($"RLS not enabled on: {string.Join(", ", notEnabled)}");
        }
        if (notForced.Length > 0)
        {
            problems.Add($"FORCE ROW LEVEL SECURITY not set on: {string.Join(", ", notForced)}");
        }
        if (noPolicy.Length > 0)
        {
            problems.Add($"no policy defined on: {string.Join(", ", noPolicy)}");
        }
        if (noSharePolicy.Length > 0)
        {
            problems.Add($"'{ShareRlsPolicy.PolicyName}' policy missing on: {string.Join(", ", noSharePolicy)}");
        }

        if (problems.Count > 0)
        {
            var message =
                "Row Level Security self-check failed. Tenant-scoped tables must have RLS enabled, forced, a " +
                $"tenant_isolation policy and the '{ShareRlsPolicy.PolicyName}' policy. " +
                string.Join("; ", problems) +
                ". Add a migration that runs ENABLE + FORCE ROW LEVEL SECURITY and creates a tenant_isolation " +
                $"policy; a missing '{ShareRlsPolicy.PolicyName}' means the table was not in the set " +
                $"{nameof(ReconcileShareRlsPoliciesAsync)} just reconciled.";
            logger.LogCritical("{Message}", message);
            throw new InvalidOperationException(message);
        }

        await using (var ownerCmd = connection.CreateCommand())
        {
            ownerCmd.CommandText =
                "SELECT tablename, tableowner FROM pg_tables WHERE schemaname = 'public' AND tablename = ANY(@tables) AND tableowner != @migrator";
            var ownerParam = ownerCmd.CreateParameter();
            ownerParam.ParameterName = "@tables";
            ownerParam.Value = tables;
            ownerCmd.Parameters.Add(ownerParam);
            AddMigratorRole(ownerCmd);

            var badOwners = new List<string>();
            await using var ownerReader = await ownerCmd.ExecuteReaderAsync(cancellationToken);
            while (await ownerReader.ReadAsync(cancellationToken))
            {
                badOwners.Add($"{ownerReader.GetString(0)} (owner: {ownerReader.GetString(1)})");
            }

            if (badOwners.Count > 0)
            {
                var message =
                    $"Table ownership check failed. Tenant-scoped tables must be owned by '{migratorRole}', " +
                    "the user of the migrator connection string. " +
                    $"Misowned tables: {string.Join(", ", badOwners)}. " +
                    "Re-run docs/postgres/bootstrap-roles.sql or the 00-init.sh container init script.";
                logger.LogCritical("{Message}", message);
                throw new InvalidOperationException(message);
            }
        }

        await using (var defAclCmd = connection.CreateCommand())
        {
            defAclCmd.CommandText = """
                SELECT 1 FROM pg_default_acl d
                JOIN pg_roles r ON d.defaclrole = r.oid
                WHERE r.rolname = @migrator
                  AND d.defaclnamespace = (SELECT oid FROM pg_namespace WHERE nspname = 'public')
                """;
            AddMigratorRole(defAclCmd);
            var result = await defAclCmd.ExecuteScalarAsync(cancellationToken);
            if (result is null)
            {
                var message =
                    $"ALTER DEFAULT PRIVILEGES FOR ROLE \"{migratorRole}\" IN SCHEMA public is not configured. " +
                    "Re-run docs/postgres/bootstrap-roles.sql or the 00-init.sh container init script.";
                logger.LogCritical("{Message}", message);
                throw new InvalidOperationException(message);
            }
        }

        // Secondary check: if the connected role bypasses RLS, all of the above
        // is cosmetic. This is the single most common silent failure mode -- in
        // dev the app typically connects as the Postgres bootstrap superuser.
        await using (var roleCmd = connection.CreateCommand())
        {
            roleCmd.CommandText =
                "SELECT current_user, rolsuper, rolbypassrls FROM pg_roles WHERE rolname = current_user";
            await using var reader = await roleCmd.ExecuteReaderAsync(cancellationToken);
            if (await reader.ReadAsync(cancellationToken))
            {
                var user = reader.GetString(0);
                var isSuper = reader.GetBoolean(1);
                var bypassRls = reader.GetBoolean(2);

                if (isSuper || bypassRls)
                {
                    logger.LogWarning(
                        "Database user '{User}' bypasses Row Level Security (superuser={IsSuper}, bypassrls={BypassRls}). " +
                        "Tenant isolation is NOT enforced at runtime. Switch the runtime connection to a role that does not " +
                        "('nocturne_app' by default) to enable RLS enforcement.",
                        user, isSuper, bypassRls);
                }
                else
                {
                    logger.LogInformation(
                        "Row Level Security self-check passed for {Count} tenant-scoped tables (runtime role: {User})",
                        tables.Length, user);
                }
            }
        }

        void AddMigratorRole(DbCommand command)
        {
            var parameter = command.CreateParameter();
            parameter.ParameterName = "@migrator";
            parameter.Value = migratorRole;
            command.Parameters.Add(parameter);
        }
    }

    /// <summary>
    /// Verifies that the context pool is opened only through <see cref="TenantConnectionInterceptor"/>:
    /// the <see cref="NpgsqlDataSource"/> that raw ADO.NET resolves is a different pool, and it keeps
    /// Npgsql's session reset on pool return. A raw open of the context pool would read a previous
    /// lessee's RLS session state, and leave its own for the next.
    /// </summary>
    internal static void VerifyContextPoolIsolation(NpgsqlDataSource contexts, NpgsqlDataSource raw)
    {
        if (ReferenceEquals(contexts, raw))
        {
            throw new InvalidOperationException(
                "The NpgsqlDataSource registered for raw ADO.NET is the pool NocturneDbContext opens. " +
                "That pool skips the session reset on pool return, so a raw open would read another " +
                "lessee's RLS session state.");
        }

        var csb = new NpgsqlConnectionStringBuilder(raw.ConnectionString);
        if (csb.NoResetOnClose || csb.Multiplexing)
        {
            throw new InvalidOperationException(
                "The NpgsqlDataSource registered for raw ADO.NET does not reset a connection on pool " +
                $"return (NoResetOnClose={csb.NoResetOnClose}, Multiplexing={csb.Multiplexing}), so a " +
                "raw open would read another lessee's RLS session state.");
        }
    }

    /// <summary>
    /// Verifies that the options <see cref="NocturneDbContext"/> is built with open the context pool
    /// and carry <see cref="TenantConnectionInterceptor"/>. That pool skips the session reset, so a
    /// context opening it without the interceptor would read the previous lessee's RLS session state.
    /// </summary>
    internal static void VerifyContextInterceptor(IDbContextOptions options, NpgsqlDataSource contexts)
    {
#pragma warning disable EF1001 // The data source a context opens is exposed only on the internal options extension.
        var dataSource = options.FindExtension<NpgsqlOptionsExtension>()?.DataSource;
#pragma warning restore EF1001
        if (!ReferenceEquals(dataSource, contexts))
        {
            throw new InvalidOperationException(
                "NocturneDbContext does not open the registered context pool, so the startup checks on " +
                "that pool do not cover the connections it opens.");
        }

        if (options.FindExtension<CoreOptionsExtension>()?.Interceptors?.OfType<TenantConnectionInterceptor>().Any() != true)
        {
            throw new InvalidOperationException(
                "NocturneDbContext opens the context pool without TenantConnectionInterceptor. That pool " +
                "skips the session reset on pool return, so a context would read another lessee's RLS " +
                "session state.");
        }
    }
}

/// <summary>The applied migrations a build does not have.</summary>
/// <param name="Ahead">Newer than its newest: a newer build applied them.</param>
/// <param name="Removed">Older than its newest: they left the codebase after they ran here (folded,
/// regenerated or reverted), or came from a branch build.</param>
public sealed record UnknownMigrations(IReadOnlyList<string> Ahead, IReadOnlyList<string> Removed);
