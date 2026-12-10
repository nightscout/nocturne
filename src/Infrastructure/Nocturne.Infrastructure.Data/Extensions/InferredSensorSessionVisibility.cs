using Microsoft.EntityFrameworkCore;
using Nocturne.Core.Constants;

namespace Nocturne.Infrastructure.Data.Extensions;

/// <summary>
/// Writes <see cref="Entities.V4.DeviceEventEntity.InferenceHidden"/>, the mark behind
/// <see cref="NocturneDbContext.InferredSensorSessionFilterKey"/>.
/// </summary>
/// <remarks>
/// The tenant's data quality settings write calls it in the transaction that saves the section, so the
/// mark and the setting never disagree for a reader; the inference calls it at the start of each live
/// pass and of the cleanup, to repair a mark a pass racing the settings write left behind. The rows are
/// saved as tracked entities, not updated in bulk, so their update stamp moves and a v3 history client
/// is told of a start that shows again. A tenant holds a few such rows, one for each sensor change the
/// inference found. The write runs with the history clamp lifted
/// (<see cref="HistoryClampLiftExtensions"/>): the mark is the tenant's, not the writer's, and a clamped
/// writer marks the starts its clamp hides from it too. It returns only a count.
/// </remarks>
public static class InferredSensorSessionVisibility
{
    /// <summary>
    /// Marks every inferred session event of the tenant hidden when <paramref name="hidden"/>, else
    /// shows them. Soft-deleted rows follow, so a row restored later carries the current state.
    /// </summary>
    /// <returns>The number of rows whose mark changed.</returns>
    public static Task<int> SetInferredSensorSessionsHiddenAsync(
        this NocturneDbContext db, bool hidden, CancellationToken ct = default)
        => db.WriteWithHistoryClampLiftedAsync(
            async token =>
            {
                var rows = await db.DeviceEvents
                    .IgnoreQueryFilters([NocturneDbContext.InferredSensorSessionFilterKey, NocturneDbContext.SoftDeleteFilterKey])
                    .Where(e => e.DataSource == DataSources.SensorSessionInference && e.InferenceHidden != hidden)
                    .ToListAsync(token);
                if (rows.Count == 0)
                    return 0;

                foreach (var row in rows)
                    row.InferenceHidden = hidden;

                await db.SaveChangesAsync(token);
                return rows.Count;
            },
            ct);
}
