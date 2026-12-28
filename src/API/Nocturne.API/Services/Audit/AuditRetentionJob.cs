using Nocturne.Core.Contracts.Audit;
using Nocturne.Core.Contracts.Jobs;
using Nocturne.Infrastructure.Data;
using Nocturne.Infrastructure.Data.Extensions;
using Nocturne.Infrastructure.Data.Services;

namespace Nocturne.API.Services.Audit;

/// <summary>
/// Purges a tenant's expired audit log records at the platform default retention
/// (<c>Audit:DefaultReadAuditRetentionDays</c> / <c>Audit:DefaultMutationRetentionDays</c>); the
/// tenant's own <see cref="TenantAuditConfig"/> value overrides the default in either direction. The
/// value is read from the store and not from <see cref="ITenantAuditConfigCache"/>, whose copy can be
/// out of date, because a purge cannot be undone. Deletes in batches to avoid WAL bloat.
/// </summary>
[WriteBackEffect(WriteBackEffect.TouchesNoSentRow, "Deletes only read_access_log and mutation_audit_log rows past retention, which write-back never sends. The guard reads the shared purge helper's table as unresolved, hence the declaration.")]
public class AuditRetentionJob(
    IConfiguration configuration,
    ILogger<AuditRetentionJob> logger) : IScheduledJob
{
    internal const string JobName = "audit-retention";

    internal static readonly TimeSpan Interval = TimeSpan.FromDays(1);

    private const int BatchSize = 10_000;

    public string Name => JobName;

    public JobEnrolment Enrolment => JobEnrolment.PerTenant;

    public async Task<JobOutcome> RunAsync(JobRun run, CancellationToken ct)
    {
        var tenantId = run.RequiredTenant.TenantId;
        var contexts = run.Services.GetRequiredService<INocturneDbContextFactory>();
        var config = await run.Services.GetRequiredService<IAuditConfigStore>().GetAsync(ct);

        var readDeleted = 0;
        var mutationDeleted = 0;

        if (AuditRetentionPolicy.ResolveReadDays(config.ReadAuditRetentionDays, configuration) is { } read)
        {
            readDeleted = await PurgeBatchedAsync(
                contexts, tenantId, "read_access_log", TimeSpan.FromDays(read), ct);
        }

        if (AuditRetentionPolicy.ResolveMutationDays(config.MutationAuditRetentionDays, configuration) is { } mutation)
        {
            mutationDeleted = await PurgeBatchedAsync(
                contexts, tenantId, "mutation_audit_log", TimeSpan.FromDays(mutation), ct);
        }

        if (readDeleted > 0 || mutationDeleted > 0)
        {
            logger.LogInformation(
                "Audit retention purge for tenant {TenantId}: {ReadDeleted} read, {MutationDeleted} mutation records deleted",
                tenantId, readDeleted, mutationDeleted);
        }

        return JobOutcome.Resume(null, run.StartedAt + Interval);
    }

    /// <summary>
    /// Deletes audit records from the specified table older than the retention window.
    /// </summary>
    /// <returns>Total number of records deleted.</returns>
    internal virtual Task<int> PurgeBatchedAsync(
        INocturneDbContextFactory contexts, Guid tenantId, string table, TimeSpan minAge, CancellationToken ct) =>
        contexts.PurgeOlderThanAsync(tenantId, table, AgeColumn, minAge, BatchSize, ct: ct);

    /// <summary>Age column on both audit tables.</summary>
    internal const string AgeColumn = "created_at";
}
