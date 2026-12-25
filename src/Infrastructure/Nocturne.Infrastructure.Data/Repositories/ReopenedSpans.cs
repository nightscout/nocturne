using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Nocturne.Core.Contracts.Events;
using Nocturne.Infrastructure.Data.Extensions;

namespace Nocturne.Infrastructure.Data.Repositories;

/// <summary>
/// Announces the state spans a bulk delete or a purge opened again, which such a delete, naming no record, would leave
/// a client showing as ended.
/// </summary>
public static class ReopenedSpans
{
    /// <summary>
    /// Publishes, as updated by a live write and as now stored, those of <paramref name="reopened"/> that are live and
    /// that the caller's history clamp does not hide: a later step of the delete can have deleted or ended one an
    /// earlier step opened. Of more than <see cref="AuditedBulkDeleteExtensions.BroadcastMaterializationCap"/>, the
    /// newest are published, which are the ones that can be running.
    /// </summary>
    /// <remarks>
    /// Called once the delete has committed and been published. Uncancellable, and a failed read is only logged, since
    /// neither undoes the delete.
    /// </remarks>
    /// <param name="db">The context the spans are read through, whose history clamp decides which are told of.</param>
    /// <param name="reopened">The ids the delete collected.</param>
    /// <param name="changes">Told of the spans, when there is one.</param>
    /// <param name="logger">Told of a failed read, when there is one.</param>
    public static async Task AnnounceAsync(
        NocturneDbContext db, IReadOnlyCollection<Guid> reopened, IRecordChangePublisher? changes, ILogger? logger)
    {
        if (reopened.Count == 0 || changes is null)
            return;

        List<Entities.StateSpanEntity> rows;
        try
        {
            Guid[] ids = [.. reopened];
            rows = await db.ReadPlannedForAsync(
                ids.Length,
                token => db.StateSpans.AsNoTracking()
                    .Where(s => ids.Contains(s.Id))
                    .OrderByDescending(s => s.StartTimestamp).ThenByDescending(s => s.Id)
                    .Take(AuditedBulkDeleteExtensions.BroadcastMaterializationCap)
                    .ToListAsync(token),
                CancellationToken.None);
        }
        catch (Exception ex) when (StoreFailure.Is(ex))
        {
            logger?.LogWarning(ex, "{Count} state spans a delete opened again could not be read, so no client is told", reopened.Count);
            return;
        }

        if (rows.Count > 0)
            await changes.PublishAsync(StateSpanRepository.ChangeOfReopened(rows), CancellationToken.None);
    }
}
