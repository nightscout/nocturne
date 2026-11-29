using Microsoft.EntityFrameworkCore;
using Moq;
using Nocturne.Core.Contracts.Alerts;
using Nocturne.Core.Models.Alerts;
using Nocturne.Infrastructure.Data;
using Nocturne.Infrastructure.Data.Services;

namespace Nocturne.API.Tests.Services.Alerts;

/// <summary>
/// <see cref="IAlertRepository.RecordSnoozeAsync"/> over an EF InMemory store, which cannot run the
/// repository's <c>ExecuteUpdate</c>: the same claim on the open alarm and the snooze and count that
/// were read, made as a tracked save with its timeline event.
/// </summary>
internal static class InMemorySnoozeClaims
{
    public static Mock<IAlertRepository> RecordingSnoozesIn(
        this Mock<IAlertRepository> repository, INocturneDbContextFactory store)
    {
        repository
            .Setup(r => r.RecordSnoozeAsync(
                It.IsAny<Guid>(), It.IsAny<DateTime?>(), It.IsAny<int>(), It.IsAny<DateTime>(), It.IsAny<int>(),
                It.IsAny<AlertActor>(), It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
            .Returns(async (Guid instanceId, DateTime? readUntil, int readCount, DateTime snoozedUntil, int snoozeCount,
                AlertActor actor, DateTime snoozedAt, CancellationToken ct) =>
            {
                await using var db = await store.CreateAsync(ct);
                var instance = await db.AlertInstances.IgnoreQueryFilters().Include(i => i.AlertExcursion)
                    .SingleAsync(i => i.Id == instanceId, ct);
                if (instance.ResolvedAt is not null || instance.AlertExcursion?.EndedAt is not null
                    || instance.SnoozedUntil != readUntil || instance.SnoozeCount != readCount)
                    return false;
                instance.SnoozedUntil = snoozedUntil;
                instance.SnoozeCount = snoozeCount;
                AlertExcursionEventLog.Add(
                    db, instance.TenantId, instance.AlertExcursionId, AlertExcursionEventKind.Snoozed, actor, snoozedAt,
                    instanceId, snoozedUntil);
                await db.SaveChangesAsync(ct);
                return true;
            });
        return repository;
    }
}
