using System.Data.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Nocturne.Infrastructure.Data.Services;
using Npgsql;

namespace Nocturne.API.Services.Auth;

/// <summary>
/// Copies <c>subjects.username</c> onto <c>tenant_members.username</c> for the members who joined
/// before enrolment wrote it there, so the unique index on the membership covers them too.
/// </summary>
/// <remarks>
/// Runs at startup with the other data passes. A username is copied only where its tenant has no
/// other claim on it: it is left NULL, for every membership that would take it, when two or more
/// memberships of the tenant would get it or one already holds it. Nothing is renamed. The
/// comparison is the index's, equality on the stored value. Each tenant is one statement, so a
/// membership enrolled meanwhile can only make that statement fail on the index, never leave a
/// duplicate; the tenant is run once more, and reported unfinished if that fails too.
/// <para>
/// A run after a skipped duplicate is resolved by hand copies the freed username. Logs carry counts
/// and tenant ids only: a username or a membership is personal data.
/// </para>
/// </remarks>
internal static class MemberUsernameBackfill
{
    internal readonly record struct Summary(
        int TenantsChecked, int Copied, int DuplicateGroupsSkipped, IReadOnlyList<Guid> FailedTenants)
    {
        public int TenantsFailed => FailedTenants.Count;
    }

    public static Task<Summary> RunAsync(IServiceProvider services, CancellationToken ct = default) =>
        RunAsync(
            services.GetRequiredService<INocturneDbContextFactory>(),
            services.GetRequiredService<ILoggerFactory>().CreateLogger(typeof(MemberUsernameBackfill)),
            ct);

    /// <summary>
    /// Copies through <paramref name="contexts"/>, a factory with no scope whose contexts read as no reader.
    /// Only the tenants with a membership to copy are visited. The platform context that finds them sets
    /// no subject, so <c>subject_pin</c>, the one policy on <c>subjects</c> and <c>tenant_members</c>,
    /// admits every row and no tenant with work is missed.
    /// </summary>
    internal static async Task<Summary> RunAsync(
        INocturneDbContextFactory contexts,
        ILogger logger,
        CancellationToken ct)
    {
        IReadOnlyList<Guid> tenants;
        await using (var platform = await contexts.CreatePlatformAsync(ct))
            tenants = await platform.Database.SqlQueryRaw<Guid>(TenantsWithWorkSql).ToListAsync(ct);

        return await RunAsync(tenants, tenant => CopyTenantAsync(contexts, tenant, ct), logger, ct);
    }

    /// <summary>
    /// Runs <paramref name="copyTenant"/> for each tenant. A tenant whose statement fails on the unique index
    /// lost a race to a membership enrolled meanwhile, so it is run once more and the new holder is skipped.
    /// A second failure, or any other database failure, leaves the tenant unfinished.
    /// </summary>
    internal static async Task<Summary> RunAsync(
        IReadOnlyList<Guid> tenants,
        Func<Guid, Task<(int Copied, int Skipped)>> copyTenant,
        ILogger logger,
        CancellationToken ct)
    {
        var copied = 0;
        var skipped = 0;
        var failedTenants = new List<Guid>();
        foreach (var tenant in tenants)
        {
            ct.ThrowIfCancellationRequested();
            for (var attempt = 1; ; attempt++)
            {
                try
                {
                    var result = await copyTenant(tenant);
                    copied += result.Copied;
                    skipped += result.Skipped;
                    break;
                }
                catch (PostgresException ex) when (attempt == 1 && IsLostRace(ex))
                {
                    logger.LogDebug(
                        "Tenant {TenantId} lost a race on the username index; running it once more", tenant);
                }
                catch (DbException ex)
                {
                    failedTenants.Add(tenant);
                    LogTenantFailed(logger, ex, tenant);
                    break;
                }
                catch (RetryLimitExceededException ex)
                {
                    failedTenants.Add(tenant);
                    LogTenantFailed(logger, ex, tenant);
                    break;
                }
            }
        }

        var summary = new Summary(tenants.Count, copied, skipped, failedTenants);
        logger.LogInformation(
            "Member usernames: checked {Tenants} tenants, copied {Copied} onto memberships, skipped {Skipped} duplicate groups, failed on {TenantsFailed} tenants",
            summary.TenantsChecked, summary.Copied, summary.DuplicateGroupsSkipped, summary.TenantsFailed);
        return summary;
    }

    /// <summary>
    /// Copies one tenant's free usernames and counts the groups left NULL: distinct usernames, so a
    /// group of three memberships counts once.
    /// </summary>
    internal static async Task<(int Copied, int Skipped)> CopyTenantAsync(
        INocturneDbContextFactory contexts, Guid tenant, CancellationToken ct)
    {
        await using var db = await contexts.CreateForTenantAsync(tenant, ct);
        var copied = await db.Database.ExecuteSqlRawAsync(CopySql, [new NpgsqlParameter("tenant", tenant)], ct);
        var skipped = await db.Database.SqlQueryRaw<int>(SkippedSql, new NpgsqlParameter("tenant", tenant))
            .SingleAsync(ct);
        return (copied, skipped);
    }

    private static bool IsLostRace(PostgresException ex) =>
        ex is { SqlState: PostgresErrorCodes.UniqueViolation, ConstraintName: MemberUsernameIndex };

    private static void LogTenantFailed(ILogger logger, Exception ex, Guid tenant) =>
        logger.LogError(ex,
            "Could not copy the member usernames of tenant {TenantId} (SQLSTATE {SqlState}); they are copied on the next start or `migrate` run",
            tenant, (ex as PostgresException)?.SqlState);

    private const string MemberUsernameIndex = "ix_tenant_members_tenant_username";

    private const string TenantsWithWorkSql = """
        SELECT DISTINCT m.tenant_id AS "Value"
        FROM tenant_members m
        JOIN subjects s ON s.id = m.subject_id
        WHERE m.username IS NULL AND s.username IS NOT NULL
        """;

    private const string CopySql = """
        WITH candidates AS (
            SELECT m.id, s.username
            FROM tenant_members m
            JOIN subjects s ON s.id = m.subject_id
            WHERE m.tenant_id = @tenant AND m.username IS NULL AND s.username IS NOT NULL
        ),
        free AS (
            SELECT c.username
            FROM candidates c
            WHERE NOT EXISTS (
                SELECT 1 FROM tenant_members h WHERE h.tenant_id = @tenant AND h.username = c.username)
            GROUP BY c.username
            HAVING count(*) = 1
        )
        UPDATE tenant_members m
        SET username = c.username, sys_updated_at = now()
        FROM candidates c
        JOIN free f ON f.username = c.username
        WHERE m.id = c.id AND m.username IS NULL
        """;

    private const string SkippedSql = """
        SELECT count(DISTINCT s.username)::int AS "Value"
        FROM tenant_members m
        JOIN subjects s ON s.id = m.subject_id
        WHERE m.tenant_id = @tenant AND m.username IS NULL AND s.username IS NOT NULL
        """;
}
