using Nocturne.API.Services.Alerts;
using Nocturne.API.Services.Auth;
using Nocturne.API.Services.Identity;
using Nocturne.Infrastructure.Data.Configuration;
using Nocturne.Infrastructure.Data.Extensions;
using Nocturne.Infrastructure.Data.Interceptors;

namespace Nocturne.API.Services.Database;

/// <summary>
/// The database work done before the API serves. <see cref="ApplyAsync"/> brings the database up to
/// this build; the <c>migrate</c> command (<see cref="MigrateCommand"/>) runs it on its own, and a
/// start runs it unless <see cref="PostgreSqlConfiguration.StartupMigrations"/> is
/// <see cref="StartupMigrations.Verify"/>.
/// </summary>
internal static class DatabaseStartup
{
    /// <summary>
    /// The migrations, then what is derived from this build's code: the share policies, the tenant
    /// tables' storage parameters and the team membership reasons, then the passes that rewrite rows
    /// into the format this build reads. Every part is idempotent, so a second run changes nothing.
    /// </summary>
    /// <remarks>
    /// Run once per update, by the newest build, before it serves. The data passes must finish before
    /// it reads: <see cref="CredentialAtRestStartupTask"/> and <see cref="ConditionSchemaMigration"/>
    /// give the reason.
    /// </remarks>
    public static async Task ApplyAsync(
        IServiceProvider services, string migratorConnectionString, CancellationToken ct)
    {
        using (var scope = services.CreateScope())
        {
            var logger = Logger(services);
            var interceptor = scope.ServiceProvider.GetRequiredService<TenantConnectionInterceptor>();
            await DatabaseInitializationExtensions.RunMigrationsAsync(migratorConnectionString, logger, interceptor, ct);

            // Derived from ShareDataCategories, so the live policies cannot drift from the code.
            await DatabaseInitializationExtensions.ReconcileShareRlsPoliciesAsync(migratorConnectionString, logger, ct);

            // See TenantTableStorageParameters for why.
            await DatabaseInitializationExtensions.ReconcileTenantTableStorageParametersAsync(migratorConnectionString, logger, ct);

            var startedAt = scope.ServiceProvider.GetRequiredService<TimeProvider>().GetUtcNow().UtcDateTime;
            var grantRevocation = scope.ServiceProvider.GetRequiredService<GrantRevocationService>();
            await DatabaseInitializationExtensions.ReconcileMembershipReasonsAsync(
                migratorConnectionString,
                startedAt,
                (unit, changes, token) => TeamReasonWrites.ApplyAsync(unit, changes, grantRevocation, startedAt, token),
                logger,
                ct);
        }

        await CredentialAtRestStartupTask.RunAsync(services, ct);
        await ConditionSchemaMigration.RunAsync(services, ct);
    }

    /// <summary>
    /// What a start does before it serves: <see cref="ApplyAsync"/>, or under
    /// <see cref="StartupMigrations.Verify"/> only the check that nothing is pending, then the
    /// work that belongs to this process rather than to the database's version.
    /// </summary>
    public static async Task StartAsync(
        IServiceProvider services, string migratorConnectionString, StartupMigrations mode, CancellationToken ct)
    {
        if (mode == StartupMigrations.Apply)
        {
            await ApplyAsync(services, migratorConnectionString, ct);
        }
        else
        {
            using var scope = services.CreateScope();
            await DatabaseInitializationExtensions.VerifyMigratedAsync(
                migratorConnectionString,
                Logger(services),
                scope.ServiceProvider.GetRequiredService<TenantConnectionInterceptor>(),
                ct);
        }

        // Background job records left Pending/Running by a previous process are orphans:
        // the detached tasks died with it. Mark them Interrupted so polls report the truth.
        await DatabaseInitializationExtensions.MarkInterruptedJobsAsync(
            migratorConnectionString,
            BackgroundJobLiveStates.ByTable,
            Logger(services),
            ct);

        // RLS, ownership, default privileges, and the context pool's isolation under the app role.
        await services.ValidateDatabaseConfigurationAsync(ct);

        // Config-managed OIDC providers, which foreign keys reference.
        await OidcProviderService.SyncConfigProvidersAsync(services);
    }

    private static ILogger Logger(IServiceProvider services) =>
        services.GetRequiredService<ILoggerFactory>().CreateLogger(typeof(DatabaseStartup));
}
