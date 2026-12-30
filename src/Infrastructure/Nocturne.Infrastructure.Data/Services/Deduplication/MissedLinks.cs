using Microsoft.Extensions.Logging;
using Nocturne.Core.Contracts.Events;
using Nocturne.Core.Contracts.Infrastructure;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Models;
using Nocturne.Infrastructure.Data.Extensions;
using Nocturne.Infrastructure.Data.Repositories;
using static Nocturne.Infrastructure.Data.Services.Deduplication.LinkedRecordTypes;

namespace Nocturne.Infrastructure.Data.Services.Deduplication;

/// <summary>
/// Links the records whose insert-time pass failed or never ran: a write links its records after it has
/// committed them, so a failure between the two leaves a dose from two sources counted twice.
/// </summary>
/// <remarks>
/// <para>
/// Only a live record younger than <see cref="SingletonLinkRetention"/> is read, as an older one with no link may be
/// one whose link was pruned. Within that, a run starts <see cref="Overlap"/> before where the last one ended, so the
/// day is read once and not on every run. A run that reached its last page starts again from the same place: the
/// records it linked are no longer read.
/// </para>
/// <para>
/// A write under way may still link its own records. The linker takes the tenant's write lock and skips a record that
/// is linked, so the two end with one link.
/// </para>
/// <para>
/// A failure is logged and does not fail the run, whose backoff would hold up the rest of the reconciliation job. The
/// records of a pass that failed are then linked one at a time, so one that always fails keeps no other from its link,
/// and the next run starts from the same place until it is linked or too old.
/// </para>
/// </remarks>
internal sealed class MissedLinks(
    INocturneDbContextFactory contexts, IDuplicateLinker linker, ILogger logger,
    IRecordChangePublisher? changes, IDeviceEventReactor? reactor)
{
    /// <summary>
    /// How far a run reads back past the end of the last one. A record is stamped when its save begins, so an import
    /// that takes minutes to commit lands records behind a run that has passed them.
    /// </summary>
    internal static readonly TimeSpan Overlap = TimeSpan.FromHours(1);

    /// <summary>
    /// The event time one link pass spans. The linker reads every link between its first record and its last, under the
    /// lock every write's links wait for, and one page can hold an import of old records beside a live one.
    /// </summary>
    private static readonly long MaxSpanMillis = (long)TimeSpan.FromDays(1).TotalMilliseconds;

    /// <summary>The failures in a row after which a run leaves a record type to the next one.</summary>
    internal const int MaxFailures = 3;

    /// <param name="checkedThrough">Where the last run ended, null for the first.</param>
    /// <param name="now">The clock the insert stamps and the pruned links' age are read against.</param>
    /// <param name="until">The end of the run: a record stored later may be linked by its own write yet.</param>
    /// <param name="batchSize">The records of one page, each page one link pass.</param>
    /// <param name="maxBatches">
    /// The pages read of each record type, so that a backlog of readings does not hold up the doses.
    /// </param>
    /// <param name="ct">Cancellation token.</param>
    public async Task<MissedLinksResult> RunAsync(
        DateTime? checkedThrough, DateTime now, DateTime until, int batchSize, int maxBatches, CancellationToken ct)
    {
        var since = TimeBounds.Later(now - SingletonLinkRetention, checkedThrough - Overlap);
        var linked = 0;
        var complete = true;
        await using var db = await contexts.CreateAsync(ct);
        foreach (var phase in TypePhases)
        {
            (DateTime, Guid)? after = null;
            var failures = 0;
            var failed = false;
            var full = true;
            for (var batch = 0; full && failures < MaxFailures && batch < maxBatches; batch++)
            {
                MissedPage? page = null;
                await TryAsync(phase.RecordType, batchSize, async () =>
                    page = await phase.Missed(db, new MissedWindow(since, until, after, batchSize), ct));
                if (page is null)
                    break;

                full = page.Inputs.Count == batchSize;
                after = page.Last;
                foreach (var records in DuplicateMatching.TimeOrderedChunks(page.Inputs, r => r.Mills, maxSpanMillis: MaxSpanMillis))
                {
                    if (failures == MaxFailures)
                        break;
                    if (await TryAsync(phase.RecordType, records.Count, () => LinkAsync(db, phase.RecordType, records, ct)))
                        continue;
                    foreach (var record in records.Count > 1 ? records : [])
                    {
                        if (failures == MaxFailures)
                            break;
                        await TryAsync(phase.RecordType, 1, () => LinkAsync(db, phase.RecordType, [record], ct));
                    }
                }
            }

            complete &= !full && !failed;

            async Task<bool> TryAsync(RecordType recordType, int count, Func<Task> work)
            {
                try
                {
                    await work();
                    failures = 0;
                    return true;
                }
                catch (Exception ex) when (CallerCancellation.IsNot(ex, ct))
                {
                    failures++;
                    failed = true;
                    logger.LogError(ex, "Linking up to {Count} {RecordType} records that their write left without a link failed",
                        count, recordType);
                    return false;
                }
            }
        }

        return new MissedLinksResult(linked, complete ? until : checkedThrough);

        async Task LinkAsync(NocturneDbContext context, RecordType recordType, List<DeduplicationInput> records, CancellationToken token) =>
            linked += await LinkRecordsAsync(context, recordType, records, token);
    }

    private async Task<int> LinkRecordsAsync(
        NocturneDbContext db, RecordType recordType, List<DeduplicationInput> records, CancellationToken ct)
    {
        var result = await linker.DeduplicateBatchAsync(recordType, records, ct);
        // Committed, so what follows is uncancellable.
        if (recordType == RecordType.DeviceEvent)
            await TrackerRepicks.TellAsync(contexts, reactor, result.Hidden, logger, CancellationToken.None);
        if (changes is not null && result.Hidden.Count + result.Promoted.Count + result.Joined.Count > 0)
            await changes.PublishAsync(await ChangeOfAsync(db, recordType, records, result), CancellationToken.None);
        return result.RecordsLinked;
    }

    /// <summary>
    /// What clients are told of a page linked: the records reads now hide, and those they show instead. The write's
    /// own origin is not known, so it is told as live: a client that was never sent a hidden record drops nothing.
    /// v1 and v3 clients are not told, for the reason <c>ILegacyTreatmentTable.ModifiedSinceAsync</c> gives. A client
    /// follows every glucose stream, so of readings it is told only of the copies among the page's own.
    /// </summary>
    private static async Task<RecordsChanged> ChangeOfAsync(
        NocturneDbContext db, RecordType recordType, List<DeduplicationInput> records, DeduplicationBatchResult result)
    {
        if (recordType == RecordType.StateSpan)
            return await StateSpanRepository.ChangeOfLinkedAsync(
                db, new CopyMoves(result.Hidden, result.Promoted, result.Joined), CancellationToken.None);

        var readings = recordType == RecordType.SensorGlucose;
        Guid[] shown = readings ? [] : [.. result.Promoted.Union(result.Joined).Except(result.Hidden)];
        IReadOnlyCollection<Guid> hidden = readings ? [.. result.Hidden.Intersect(records.Select(r => r.RecordId))] : result.Hidden;
        return new RecordsChanged(
        [
            new RecordTypeChange(
                V4RecordTables.ModelOf(recordType), WriteOrigin.Live, [],
                await V4RecordTables.Of(recordType)!.LiveModelsAsync(db, shown, CancellationToken.None), [])
            {
                Hidden = hidden,
                Outranked = hidden,
                Reannounced = true,
            },
        ]);
    }
}
