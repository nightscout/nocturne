using Nocturne.API.Services.Alerts;
using Nocturne.API.Services.Auth;
using Nocturne.API.Services.Connectors;
using Nocturne.API.Services.Identity;
using Nocturne.API.Services.Migration;
using Nocturne.Infrastructure.Data.Configuration;
using Nocturne.Infrastructure.Data.Extensions;
using Nocturne.Infrastructure.Data.Interceptors;
using Nocturne.Infrastructure.Data.Security;

namespace Nocturne.API.Services.Database;

/// <summary>
/// The database work done before the API serves. <see cref="ApplyAsync"/> brings the database up to
/// this build; the <c>migrate</c> command (<see cref="MigrateCommand"/>) runs it on its own, and a
/// start runs its parts unless <see cref="PostgreSqlConfiguration.StartupMigrations"/> is
/// <see cref="StartupMigrations.Verify"/>, which leaves out only the migrations.
/// </summary>
/// <remarks>
/// The reconcilers and the data passes run on every start in both modes. Each is idempotent and does
/// nothing when it has nothing to do, so a start after a complete <c>migrate</c> writes nothing; and a
/// start after a <c>migrate</c> that was stopped or failed part way finishes the work, or under
/// <see cref="StartupMigrations.Verify"/> refuses to serve rows a data pass did not reach.
/// <para>
/// A database that holds migrations newer than this build was migrated by a newer build: the share
/// policies, the storage parameters and the rows are that build's, so a start leaves them alone. An
/// applied migration older than this build's newest that it does not have was removed from the
/// codebase, and does not stop it (<see cref="UnknownMigrations.Removed"/>).
/// </para>
/// </remarks>
internal static class DatabaseStartup
{
    /// <summary>
    /// The migrations, then what is derived from this build's code (the share policies, the tenant
    /// tables' storage parameters and the team membership reasons), then the configuration check, then
    /// the passes that rewrite rows into the format this build reads. Every part is idempotent.
    /// </summary>
    /// <remarks>
    /// New work that changes the database for a build is a step here, and in the start, which calls the
    /// steps itself. A part that can leave work undone returns it: work it only logs does not
    /// fail <c>migrate</c>, nor stop a <see cref="StartupMigrations.Verify"/> start from serving.
    /// <para>
    /// Run once per update, by the newest build, before it serves. The data passes must finish before
    /// it reads: <see cref="CredentialAtRestStartupTask"/> and <see cref="ConditionSchemaMigration"/>
    /// give the reason. It refuses a database a newer build migrated, and each migration and policy
    /// change waits for its table locks for a bounded time (<see cref="LockRetry.BesideServing"/>), since
    /// the previous version may still be serving.
    /// </para>
    /// </remarks>
    /// <returns>What did not finish and is tried again on the next start or <c>migrate</c> run.</returns>
    public static async Task<IReadOnlyList<string>> ApplyAsync(DatabaseSteps steps, ILogger logger, CancellationToken ct)
    {
        await steps.Migrate(true, ct);
        var unfinished = new List<string>(await steps.Reconcile(ct));
        await steps.ProtectKeyRing(ct);
        await steps.ValidateConfiguration(ct);
        unfinished.AddRange(await steps.RunDataPasses(ct));
        return unfinished;
    }

    /// <summary>
    /// What a start does before it serves: the migrations under <see cref="StartupMigrations.Apply"/>,
    /// or under <see cref="StartupMigrations.Verify"/> the check that none is pending, then the rest of
    /// <see cref="ApplyAsync"/> and the work that belongs to this process.
    /// </summary>
    public static Task StartAsync(
        IServiceProvider services, string migratorConnectionString, StartupMigrations mode, CancellationToken ct) =>
        StartAsync(Production(services, migratorConnectionString), mode, Logger(services), ct);

    /// <inheritdoc cref="StartAsync(IServiceProvider, string, StartupMigrations, CancellationToken)"/>
    /// <exception cref="InvalidOperationException">Under <see cref="StartupMigrations.Verify"/>, a
    /// migration is pending, or a data pass did not finish.</exception>
    internal static async Task StartAsync(DatabaseSteps steps, StartupMigrations mode, ILogger logger, CancellationToken ct)
    {
        var ahead = mode == StartupMigrations.Apply ? await steps.Migrate(false, ct) : await steps.Verify(ct);
        if (ahead.Count > 0)
        {
            logger.LogWarning(
                "The database holds {Count} migration(s) newer than this build ({Range}): a newer build migrated it. " +
                "This start leaves the share policies, the storage parameters, the membership reasons and the data passes to that build. " +
                "If you went back to this build on purpose, this is expected; otherwise start the newer build's image.",
                ahead.Count, DatabaseInitializationExtensions.Range(ahead));
        }
        else
        {
            await steps.Reconcile(ct);
        }

        await steps.MarkInterruptedJobs(mode, ct);
        await steps.ProtectKeyRing(ct);
        await steps.ValidateConfiguration(ct);
        await steps.SyncConfigProviders(ct);
        await steps.CheckProviderSecrets(ct);

        if (ahead.Count > 0)
        {
            return;
        }

        var unfinished = await steps.RunDataPasses(ct);
        if (mode == StartupMigrations.Verify && unfinished.Count > 0)
        {
            throw new InvalidOperationException(
                $"Not all rows are in the format this build reads: {string.Join("; ", unfinished)}. " +
                "The errors above give the cause. If it has passed (a lock, a lost connection), run `migrate` again, " +
                "then start this instance. If it fails again for the same tenants, fix their rows, or start this " +
                $"instance with PostgreSql:StartupMigrations={StartupMigrations.Apply}, which serves while the pass " +
                "stays unfinished for them.");
        }
    }

    /// <summary>
    /// The steps against the database, as the API runs them. With <paramref name="requireOverlapSafe"/>
    /// (<c>migrate --require-overlap-safe</c>), the <c>migrate</c> step refuses a pending migration not declared
    /// overlap-safe.
    /// </summary>
    internal static DatabaseSteps Production(IServiceProvider services, string migrator, bool requireOverlapSafe = false)
    {
        var logger = Logger(services);

        return new DatabaseSteps(
            Migrate: async (asOperatorStep, ct) =>
            {
                using var scope = services.CreateScope();
                return await DatabaseInitializationExtensions.RunMigrationsAsync(
                    migrator,
                    logger,
                    scope.ServiceProvider.GetRequiredService<TenantConnectionInterceptor>(),
                    refuseAhead: asOperatorStep,
                    lockRetry: asOperatorStep ? LockRetry.BesideServing : null,
                    requireOverlapSafe: asOperatorStep && requireOverlapSafe,
                    cancellationToken: ct);
            },
            Verify: async ct =>
            {
                using var scope = services.CreateScope();
                return await DatabaseInitializationExtensions.VerifyMigratedAsync(
                    migrator, logger, scope.ServiceProvider.GetRequiredService<TenantConnectionInterceptor>(), ct);
            },
            Reconcile: async ct =>
            {
                var unfinished = new List<string>();

                // Derived from ShareDataCategories, so the live policies cannot drift from the code.
                await DatabaseInitializationExtensions.ReconcileShareRlsPoliciesAsync(migrator, logger, ct);

                // See TenantTableStorageParameters for why.
                var storage = await DatabaseInitializationExtensions.ReconcileTenantTableStorageParametersAsync(migrator, logger, ct);
                if (storage.Skipped > 0)
                    unfinished.Add($"the storage parameters of {storage.Skipped} table(s), whose lock another session held");

                using var scope = services.CreateScope();
                var startedAt = scope.ServiceProvider.GetRequiredService<TimeProvider>().GetUtcNow().UtcDateTime;
                var grantRevocation = scope.ServiceProvider.GetRequiredService<GrantRevocationService>();
                var reasonsChecked = await DatabaseInitializationExtensions.ReconcileMembershipReasonsAsync(
                    migrator,
                    startedAt,
                    (unit, changes, token) => TeamReasonWrites.ApplyAsync(unit, changes, grantRevocation, startedAt, token),
                    logger,
                    ct);
                if (!reasonsChecked)
                    unfinished.Add("the membership reasons check");

                return unfinished;
            },
            // Under Verify the older version may still be serving, and the resets it runs are not orphans.
            MarkInterruptedJobs: (mode, ct) => DatabaseInitializationExtensions.MarkInterruptedResetJobsAsync(
                migrator,
                mode == StartupMigrations.Apply ? TimeSpan.Zero : ConnectorCursorResetJobService.OlderVersionRunLimit,
                logger,
                ct),
            ProtectKeyRing: ct => KeyRingProtection.RunAsync(services, ct),
            // RLS, ownership, default privileges, and the context pool's isolation under the app role.
            ValidateConfiguration: ct => services.ValidateDatabaseConfigurationAsync(migrator, ct),
            // Config-managed OIDC providers, which foreign keys reference.
            SyncConfigProviders: _ => OidcProviderService.SyncConfigProvidersAsync(services),
            CheckProviderSecrets: ct => OidcClientSecrets.CheckStoredAsync(services, ct),
            RunDataPasses: async ct =>
            {
                await CredentialAtRestStartupTask.RunAsync(services, ct);
                var conditions = await ConditionSchemaMigration.RunAsync(services, ct);
                var usernames = await MemberUsernameBackfill.RunAsync(services, ct);
                var sources = await MigrationSourceHashRewrite.RunAsync(services, ct);
                return UnfinishedDataPasses(conditions, usernames, sources);
            });
    }

    /// <summary>What the data passes left, one entry for each pass that failed for a tenant.</summary>
    internal static IReadOnlyList<string> UnfinishedDataPasses(
        ConditionSchemaMigration.Summary conditions,
        MemberUsernameBackfill.Summary usernames,
        MigrationSourceHashRewrite.Summary sources)
    {
        var unfinished = new List<string>();
        if (conditions.TenantsFailed > 0)
            unfinished.Add($"the alert condition rewrite, which failed for {conditions.TenantsFailed} tenant(s) ({TenantIds(conditions.FailedTenants)})");
        if (usernames.TenantsFailed > 0)
            unfinished.Add($"the member username copy, which failed for {usernames.TenantsFailed} tenant(s) ({TenantIds(usernames.FailedTenants)})");
        if (sources.TenantsFailed > 0)
            unfinished.Add($"the migration source digests, which failed for {sources.TenantsFailed} tenant(s) ({TenantIds(sources.FailedTenants)})");
        return unfinished;
    }

    /// <summary>Tenant ids only: a refusal is read in logs that must carry no tenant's name or data.</summary>
    internal static string TenantIds(IReadOnlyList<Guid> tenants, int shown = 10) =>
        tenants.Count <= shown
            ? string.Join(", ", tenants)
            : $"{string.Join(", ", tenants.Take(shown))} and {tenants.Count - shown} more";

    private static ILogger Logger(IServiceProvider services) =>
        services.GetRequiredService<ILoggerFactory>().CreateLogger(typeof(DatabaseStartup));
}

/// <summary>
/// The parts of <see cref="DatabaseStartup"/>, each against the database. A step that returns a list
/// returns what it left: the migrations a newer build applied, or what did not finish.
/// </summary>
/// <param name="Migrate">Applies the pending migrations. Its flag is set for the <c>migrate</c> step,
/// which refuses a database a newer build migrated and waits for each lock a bounded time. Returns the
/// applied migrations newer than this build.</param>
/// <param name="Verify">Refuses a pending migration. Returns the applied migrations newer than this build.</param>
/// <param name="Reconcile">Brings what is derived from this build's code into line with it: the share policies, the
/// tenant tables' storage parameters and the team membership reasons.</param>
/// <param name="MarkInterruptedJobs">Ends the connector resets an older version left live, which nothing
/// can run again. A job the job ledger runs is resumed instead.</param>
/// <param name="ProtectKeyRing">Brings the stored Data Protection key ring under its secret
/// (<see cref="KeyRingProtection"/>). It runs after the migrations, which create its table, and before
/// anything protects or unprotects a payload: given a key it cannot decrypt, Data Protection makes a new
/// key and carries on, which leaves every stored payload unreadable while the server looks healthy.</param>
/// <param name="ValidateConfiguration">Checks row-level security, ownership, default privileges and the context pool's
/// isolation under the app role.</param>
/// <param name="SyncConfigProviders">Writes the rows of the OIDC providers the configuration defines, which foreign keys
/// reference. Only a start runs it.</param>
/// <param name="CheckProviderSecrets">Records which sign-in providers' client secrets cannot be read
/// (<see cref="OidcClientSecrets.CheckStoredAsync"/>). It runs after the key ring step, and before the
/// API serves and the platform admin bootstrap runs, which ask who can sign in.</param>
/// <param name="RunDataPasses">Rewrites rows into the format this build reads.</param>
internal sealed record DatabaseSteps(
    Func<bool, CancellationToken, Task<IReadOnlyList<string>>> Migrate,
    Func<CancellationToken, Task<IReadOnlyList<string>>> Verify,
    Func<CancellationToken, Task<IReadOnlyList<string>>> Reconcile,
    Func<StartupMigrations, CancellationToken, Task> MarkInterruptedJobs,
    Func<CancellationToken, Task> ProtectKeyRing,
    Func<CancellationToken, Task> ValidateConfiguration,
    Func<CancellationToken, Task> SyncConfigProviders,
    Func<CancellationToken, Task> CheckProviderSecrets,
    Func<CancellationToken, Task<IReadOnlyList<string>>> RunDataPasses);
