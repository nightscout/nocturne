using Nocturne.Core.Contracts.Jobs;
using Nocturne.Core.Models;

namespace Nocturne.Core.Contracts.Infrastructure;

/// <summary>
/// The current tenant's background upkeep of its duplicate groups: linking the records insert-time linking
/// missed, merging groups it left apart, moving misplaced primaries, pruning groups that never gained a second record, and
/// auditing the stored duplicate flags against the links.
/// </summary>
public interface IDuplicateReconciler
{
    /// <summary>
    /// Reconcile newly-created linked_records for the current tenant in bounded chunks,
    /// merging duplicate canonical groups. Pages links in (SysCreatedAt, Id) order from the
    /// tenant's persisted cursor up to a short lag behind the present, advancing the cursor per
    /// batch. Stops when caught up or after maxBatches. Returns groups merged and whether caught up.
    /// A batch that throws is counted against the cursor it started from; on its
    /// skipBatchAfterFailures-th failure in a row it is logged and the cursor moved past it, so a batch
    /// that always fails cannot hold the cursor. Null never skips.
    /// </summary>
    Task<ReconcileResult> ReconcileNewLinksAsync(
        int batchSize, int maxBatches, int? skipBatchAfterFailures, CancellationToken cancellationToken = default);

    /// <summary>
    /// Links, for the current tenant, the live records stored since checkedThrough that have no link: their own
    /// insert-time pass failed, or the process stopped before it. Reads at most maxBatches batches of batchSize
    /// records of each type, and none older than a day, since a record with no link may then be one whose link was pruned.
    /// Clients are told of the records it hides. A failure is logged, and the next run then starts from checkedThrough
    /// again.
    /// </summary>
    Task<MissedLinksResult> LinkMissedAsync(
        DateTimeOffset? checkedThrough, int batchSize, int maxBatches, CancellationToken cancellationToken = default);

    /// <summary>
    /// Deletes, for the current tenant, links that are the only link of their group once reconcile
    /// has passed them and they are a day old, at most maxBatches batches of batchSize. Matching
    /// reads a record with no link that old as the singleton group it was, so a group that never
    /// gained a second record costs no row. Returns the number of links deleted.
    /// </summary>
    Task<int> PruneSingletonLinksAsync(int batchSize, int maxBatches, CancellationToken cancellationToken = default);

    /// <summary>
    /// Moves, for the current tenant, the primary of every recent state span group whose closed
    /// primary a live group mate superseded or is still open beside onto the member the survivor
    /// rule picks. Groups linked before that rule existed can hold one, which reads would show as
    /// ended while a copy runs on. Finds them with one query over groups with a member open or
    /// recently started, so a tenant with none costs only that. Returns the number of groups whose
    /// primary moved.
    /// </summary>
    Task<int> RepairStateSpanPrimariesAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Reads the current tenant's linked record tables, soft-deleted rows included, for a
    /// stored duplicate flag that disagrees with the row's links, and rewrites each such flag from the
    /// links. Any disagreement is a bug in a writer. The read is paged, and only a page that found any
    /// opens a transaction. A row that commits while the read passes it is left to the next run. The
    /// caller's reads must not be history-clamped, or older rows go unread.
    /// </summary>
    /// <returns>One entry per record type that had any.</returns>
    Task<IReadOnlyList<DuplicateFlagDrift>> AuditDuplicateFlagsAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Moves, for the current tenant, the primary of every duplicate group a relay connector's copy leads
    /// and another source also holds onto the member the survivor rule picks, a slice at a time, silently
    /// and with one audit row per slice that moved any. The caller's reads must not be history-clamped.
    /// </summary>
    /// <returns>Where the next slice resumes, and the model types of the groups it moved.</returns>
    Task<RelayPrimaryRepickSlice> RepickRelayPrimariesAsync(JobCursor? from, CancellationToken cancellationToken = default);

    /// <summary>
    /// Splits, for the current tenant, the duplicate groups that hide a second dose the same app sent, a
    /// slice at a time. No client is sent the doses it shows: it announces the types it split with no
    /// record, and logs how many groups it split and left. The caller's reads must not be history-clamped.
    /// </summary>
    /// <returns>Where the next slice resumes, or null when every group has been walked.</returns>
    Task<JobCursor?> SplitHiddenDosesAsync(JobCursor? from, CancellationToken cancellationToken = default);

    /// <summary>
    /// Merges the current tenant's stored boluses and temp basals that the matching rules now join, and the carbs that one
    /// source holds several times, for groups left apart under an older rule. Walks them in time order in small steps,
    /// each a transaction of its own, and announces the types it merged. Merging again changes nothing. The
    /// caller's reads must not be history-clamped.
    /// </summary>
    /// <param name="from">Where the slice starts, or null for the beginning.</param>
    /// <param name="skipFailingSteps">Whether a step that throws is logged and passed over rather than thrown.</param>
    /// <param name="cancellationToken">Cancels the walk.</param>
    /// <returns>Where the next slice resumes, or null when every dose has been walked.</returns>
    Task<JobCursor?> MergeStoredDosesAsync(
        JobCursor? from, bool skipFailingSteps, CancellationToken cancellationToken = default);
}

/// <summary>A run of <see cref="IDuplicateReconciler.LinkMissedAsync"/>.</summary>
/// <param name="Linked">The records linked.</param>
/// <param name="CheckedThrough">What the next run takes: when every record stored before it was found linked.</param>
public sealed record MissedLinksResult(int Linked, DateTimeOffset? CheckedThrough);

/// <summary>One slice of <see cref="IDuplicateReconciler.RepickRelayPrimariesAsync"/>.</summary>
/// <param name="Next">Where the next slice resumes, or null when every group has been walked.</param>
/// <param name="MovedModels">The model types of the records whose group the slice moved, each once.</param>
public sealed record RelayPrimaryRepickSlice(JobCursor? Next, IReadOnlyList<Type> MovedModels);
