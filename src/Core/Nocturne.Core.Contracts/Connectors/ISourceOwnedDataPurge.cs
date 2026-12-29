using Nocturne.Core.Models.Connectors;

namespace Nocturne.Core.Contracts.Connectors;

/// <summary>
/// Deletes the rows a <see cref="RecordSelector"/> names outside the glucose tables, and releases the
/// re-import tombstones of every table including glucose, attributed to the scope's audit actor, as
/// the scope's reader.
/// </summary>
public interface ISourceOwnedDataPurge
{
    /// <summary>
    /// Soft-deletes every non-glucose row <paramref name="selector"/> names, stamping each as a user
    /// delete so no sync re-imports it, and records its bulk summaries under the selector's
    /// <see cref="RecordSelector.Scope"/>: one per table, and one more for the state spans when override spans go
    /// with the statuses that opened them. The result counts records as
    /// <see cref="ISourceOwnedDataReader.CountsBySourceAsync"/> does, so a profile store that several
    /// tables hold parts of counts once and every other table counts by its rows. An override span that a
    /// deleted device status opened goes with it. One that a status that stays carries is kept, even when
    /// <paramref name="selector"/> names the span itself. A patient record that a sync had deleted is then erased
    /// after the retention time too. It is not counted, and its sender may still send it again.
    /// </summary>
    /// <remarks>
    /// Rows the loop app AAPS recorded itself are marked, so that v3 clients are told neither of their delete nor of the
    /// copy reads show in place of one.
    /// </remarks>
    Task<SourcePurgeResult> SoftDeleteAsync(RecordSelector selector, CancellationToken ct);

    /// <summary>
    /// The rows of treatments, by model, that a <see cref="SoftDeleteAsync"/> of <paramref name="selector"/> would delete
    /// and that start from <paramref name="since"/> on or still run at <paramref name="now"/>.
    /// </summary>
    Task<ILookup<Type, Guid>> CurrentTreatmentRowsAsync(RecordSelector selector, DateTime since, DateTime now, CancellationToken ct);

    /// <summary>
    /// Releases every user tombstone of the rows <paramref name="selector"/> names, glucose included and
    /// those of earlier deletes too, so their sender can send them again. The rows stay deleted.
    /// </summary>
    Task AllowReimportAsync(RecordSelector selector, CancellationToken ct);
}
