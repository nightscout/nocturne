using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Nocturne.Core.Contracts.Jobs;
using Nocturne.Infrastructure.Data;
using Nocturne.Infrastructure.Data.Services;

namespace Nocturne.API.Services.Wrapped;

/// <summary>
/// Ends a tenant's public year-in-review links at their expiry and forgets them
/// <see cref="WrappedLinkService.DeletedRetention"/> later.
/// </summary>
/// <remarks>
/// An expired link already serves nothing, since every public read checks <c>expires_at</c>; this deletes its route
/// and images, nulls its snapshot and stamps it revoked at its expiry, so the owners see it as deleted. A link
/// revoked longer ago than the retention is deleted with whatever still points at it. Per tenant, inactive ones
/// included, so a link of a deactivated tenant still ends.
/// </remarks>
public sealed class WrappedLinkPurgeJob(ILogger<WrappedLinkPurgeJob> logger) : IScheduledJob
{
    internal const string JobName = "wrapped-link-purge";

    internal static readonly TimeSpan Interval = TimeSpan.FromHours(1);

    public string Name => JobName;

    public JobEnrolment Enrolment => JobEnrolment.PerTenant;

    public TimeSpan Spread => Interval;

    public async Task<JobOutcome> RunAsync(JobRun run, CancellationToken ct)
    {
        var tenantId = run.RequiredTenant.TenantId;
        var now = run.StartedAt.UtcDateTime;
        var forgetBefore = now - WrappedLinkService.DeletedRetention;

        var cache = run.Services.GetRequiredService<IMemoryCache>();
        await using var unit = await DbUnitOfWork.OpenAsync(run.Services.GetRequiredService<INocturneDbContextFactory>(), ct);
        var (expired, forgotten) = await unit.CommitAsync(async t =>
        {
            var db = unit.Context;
            var routes = await db.WrappedLinkRoutes
                .Where(r => r.TenantId == tenantId && r.ExpiresAt <= now)
                .Select(r => r.TokenHash)
                .ToListAsync(t);
            foreach (var hash in routes)
                unit.EvictAtEnd(() => WrappedPublicReader.Evict(cache, hash));
            await db.WrappedLinkRoutes.Where(r => r.TenantId == tenantId && r.ExpiresAt <= now).ExecuteDeleteAsync(t);
            await db.WrappedLinkImages
                .Where(i => db.WrappedLinks.Any(l => l.Id == i.LinkId && (l.ExpiresAt <= now || l.RevokedAt != null)))
                .ExecuteDeleteAsync(t);
            var ended = await db.WrappedLinks
                .Where(l => l.RevokedAt == null && l.ExpiresAt <= now)
                .ExecuteUpdateAsync(set => set
                    .SetProperty(l => l.RevokedAt, l => l.ExpiresAt)
                    .SetProperty(l => l.Payload, (string?)null), t);
            var gone = await db.WrappedLinks.Where(l => l.RevokedAt != null && l.RevokedAt <= forgetBefore).ExecuteDeleteAsync(t);
            return (ended, gone);
        }, ct: ct);

        if (expired > 0 || forgotten > 0)
        {
            logger.LogInformation(
                "Public year-in-review links of tenant {TenantId}: ended {Expired} at expiry, removed {Forgotten}",
                tenantId, expired, forgotten);
        }

        return JobOutcome.Resume(null, run.StartedAt + Interval);
    }
}
