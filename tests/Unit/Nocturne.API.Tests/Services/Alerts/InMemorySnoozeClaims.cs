using Microsoft.EntityFrameworkCore;
using Moq;
using Nocturne.Core.Contracts.Alerts;
using Nocturne.Core.Models.Alerts;
using Nocturne.Infrastructure.Data;
using Nocturne.Infrastructure.Data.Services;

namespace Nocturne.API.Tests.Services.Alerts;

/// <summary>
/// <see cref="IAlertRepository.RecordSnoozesAsync"/> over an EF InMemory store, which cannot run the
/// repository's <c>ExecuteUpdate</c>: the same claims on the open alarms and the snoozes and counts that
/// were read, made as one tracked save with the timeline events.
/// </summary>
internal static class InMemorySnoozeClaims
{
    public static Mock<IAlertRepository> RecordingSnoozesIn(
        this Mock<IAlertRepository> repository, INocturneDbContextFactory store)
    {
        repository
            .Setup(r => r.RecordSnoozesAsync(
                It.IsAny<IReadOnlyList<SnoozeClaim>>(), It.IsAny<AlertActor>(), It.IsAny<DateTime>(),
                It.IsAny<CancellationToken>()))
            .Returns(async (IReadOnlyList<SnoozeClaim> claims, AlertActor actor, DateTime snoozedAt, CancellationToken ct) =>
            {
                await using var db = await store.CreateAsync(ct);
                var ids = claims.Select(c => c.InstanceId).ToList();
                var instances = await db.AlertInstances.IgnoreQueryFilters().Include(i => i.AlertExcursion)
                    .Where(i => ids.Contains(i.Id)).ToListAsync(ct);
                foreach (var claim in claims)
                {
                    var instance = instances.Single(i => i.Id == claim.InstanceId);
                    if (instance.ResolvedAt is not null || instance.AlertExcursion?.EndedAt is not null
                        || instance.SnoozedUntil != claim.ReadUntil || instance.SnoozeCount != claim.ReadCount)
                        return false;
                }
                foreach (var claim in claims)
                {
                    var instance = instances.Single(i => i.Id == claim.InstanceId);
                    instance.SnoozedUntil = claim.SnoozedUntil;
                    instance.SnoozeCount = claim.SnoozeCount;
                    AlertExcursionEventLog.Add(
                        db, instance.TenantId, instance.AlertExcursionId, AlertExcursionEventKind.Snoozed, actor, snoozedAt,
                        claim.InstanceId, claim.SnoozedUntil);
                }
                await db.SaveChangesAsync(ct);
                return true;
            });
        return repository;
    }
}
