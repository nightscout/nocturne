using Microsoft.EntityFrameworkCore;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Security;
using Nocturne.Tests.Shared.Infrastructure;
using Npgsql;
using Xunit;

namespace Nocturne.Infrastructure.Data.Tests.Rls;

/// <summary>
/// Shared xUnit fixture for RLS completeness tests. Spins up a PostgreSQL
/// container with the canonical docs/postgres/container-init/00-init.sh
/// bind-mounted so the nocturne_migrator + nocturne_app roles exist before
/// migrations run. Runs full EF Core migrations under the migrator role and
/// then exposes connection strings for both roles.
///
/// Deliberately seedless: the completeness, canonical-fingerprint, and
/// negative tests inspect schema metadata (pg_class, pg_policy) and don't
/// need row data. Keeping the fixture seedless makes it immune to future
/// schema drift on the seeded tables.
/// </summary>
public class RlsCompletenessFixture() : MigratedDatabase("rls_completeness")
{
    private const long MaxMegabytes = 100;

    /// <summary>
    /// Tables the suites in this collection expect the live database to have policied, cascaded
    /// and forced. Deliberately NOT <see cref="ShareRlsPolicy.TenantScopedTableNames"/>: that
    /// method produced the DDL under test, so asserting against it would only restate what the
    /// reconciler was told to do. Walks <see cref="ITenantScoped"/> CLR types instead and asks
    /// the model for each one's table, so a table dropped from the reconciler's set still
    /// appears here and the database is caught missing it.
    /// </summary>
    public IReadOnlyList<string> TenantScopedTableNames { get; private set; } = [];

    public override async Task InitializeAsync()
    {
        // A clone of the shared migrated template: migrations, the per-category share RLS policies
        // and the tenant-table storage parameters, exactly as the API applies them at startup.
        await base.InitializeAsync();

        await using var context = new NocturneDbContext(
            new DbContextOptionsBuilder<NocturneDbContext>().UseNpgsql(MigratorConnectionString).Options);

        TenantScopedTableNames = typeof(ITenantScoped).Assembly.GetTypes()
            .Where(t => t is { IsClass: true, IsAbstract: false } && typeof(ITenantScoped).IsAssignableFrom(t))
            .Select(t => context.Model.FindEntityType(t)?.GetTableName())
            .Where(n => n is not null)
            .Select(n => n!)
            .Distinct(StringComparer.Ordinal)
            .OrderBy(n => n, StringComparer.Ordinal)
            .ToList();
    }

    /// <summary>
    /// Fails the run when the tests of the collection left more in the database than a schema and small seeds.
    /// </summary>
    public override async Task DisposeAsync()
    {
        long megabytes = 0;
        try
        {
            if (TenantScopedTableNames.Count > 0)
            {
                await using var conn = await OpenMigratorConnectionAsync();
                megabytes = await conn.ScalarAsync<long>("SELECT pg_database_size(current_database()) / 1048576");
            }
        }
        finally
        {
            await base.DisposeAsync();
        }

        if (megabytes > MaxMegabytes)
        {
            throw new BulkRowsLeftInSharedDatabaseException(
                $"The database that the \"RLS completeness\" collection shares ended at {megabytes} MB, over its limit of "
                + $"{MaxMegabytes} MB. A test class that seeds rows in bulk derives from {nameof(MigratedDatabase)} "
                + "instead of joining the collection.");
        }
    }
}

/// <summary>A type of its own because xUnit prints the type of a cleanup failure, and not its message.</summary>
public sealed class BulkRowsLeftInSharedDatabaseException(string message) : Exception(message);

[CollectionDefinition("RLS completeness")]
public class RlsCompletenessCollection : ICollectionFixture<RlsCompletenessFixture>
{
}
