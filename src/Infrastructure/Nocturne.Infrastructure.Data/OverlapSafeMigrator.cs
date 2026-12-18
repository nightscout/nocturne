using System.Reflection;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.EntityFrameworkCore.Migrations.Internal;
using Microsoft.EntityFrameworkCore.Storage;
using Npgsql.EntityFrameworkCore.PostgreSQL.Migrations.Internal;

namespace Nocturne.Infrastructure.Data;

/// <summary>
/// The migrator of <c>migrate --require-overlap-safe</c>: it refuses to apply a batch that holds a
/// migration not declared <see cref="OverlapSafeAttribute"/>. It decides on the migrations EF is about to
/// apply, which EF reads from the history after it has taken its migration lock, so a migration applied
/// or added between the operator's <c>migration-plan</c> and this run cannot slip past the check.
/// </summary>
#pragma warning disable EF1001 // NpgsqlMigrator and MigratorData are internal API; PopulateMigrations is virtual.
internal sealed class OverlapSafeMigrator(
    IMigrationsAssembly migrationsAssembly,
    IHistoryRepository historyRepository,
    IDatabaseCreator databaseCreator,
    IMigrationsSqlGenerator migrationsSqlGenerator,
    IRawSqlCommandBuilder rawSqlCommandBuilder,
    IMigrationCommandExecutor migrationCommandExecutor,
    IRelationalConnection connection,
    ISqlGenerationHelper sqlGenerationHelper,
    ICurrentDbContext currentContext,
    IModelRuntimeInitializer modelRuntimeInitializer,
    IDiagnosticsLogger<DbLoggerCategory.Migrations> logger,
    IRelationalCommandDiagnosticsLogger commandLogger,
    IDatabaseProvider databaseProvider,
    IMigrationsModelDiffer migrationsModelDiffer,
    IDesignTimeModel designTimeModel,
    IDbContextOptions contextOptions,
    IExecutionStrategy executionStrategy)
    : NpgsqlMigrator(
        migrationsAssembly, historyRepository, databaseCreator, migrationsSqlGenerator, rawSqlCommandBuilder,
        migrationCommandExecutor, connection, sqlGenerationHelper, currentContext, modelRuntimeInitializer, logger,
        commandLogger, databaseProvider, migrationsModelDiffer, designTimeModel, contextOptions, executionStrategy)
{
    protected override void PopulateMigrations(
        IEnumerable<string> appliedMigrationEntries, string? targetMigration, out MigratorData parameters)
    {
        base.PopulateMigrations(appliedMigrationEntries, targetMigration, out parameters);

        var refused = parameters.AppliedMigrations
            .Where(migration => !MigrationPlan.IsDeclaredSafe(migration.GetType().GetTypeInfo()))
            .Select(migration => migration.GetId())
            .ToList();
        if (refused.Count > 0)
        {
            throw new InvalidOperationException(
                $"--require-overlap-safe: {refused.Count} pending migration(s) are not declared overlap-safe " +
                $"({string.Join(", ", refused)}). Stop the previous version, then run `migrate` without the option. " +
                "This batch applied nothing.");
        }
    }
}
#pragma warning restore EF1001
