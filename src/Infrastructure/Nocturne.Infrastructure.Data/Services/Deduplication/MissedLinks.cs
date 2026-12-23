using System.Runtime.ExceptionServices;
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
        ExceptionDispatchInfo? failure = null;
        await using var db = await contexts.CreateAsync(ct);
        foreach (var phase in TypePhases)
        {
            (DateTime, Guid)? after = null;
            var full = true;
            for (var batch = 0; full && batch < maxBatches; batch++)
            {
                var page = await phase.Missed(db, new MissedWindow(since, until, after, batchSize), ct);
                full = page.Inputs.Count == batchSize;
                after = page.Last;
                if (page.Inputs.Count == 0)
                    break;

                try
                {
                    linked += await LinkAsync(db, phase.RecordType, page.Inputs, ct);
                }
                catch (Exception ex) when (CallerCancellation.IsNot(ex, ct))
                {
                    logger.LogError(ex, "Linking {Count} {RecordType} records that their write left without a link failed",
                        page.Inputs.Count, phase.RecordType);
                    failure ??= ExceptionDispatchInfo.Capture(ex);
                }
            }

            complete &= !full;
        }

        failure?.Throw();
        return new MissedLinksResult(linked, complete ? until : checkedThrough);
    }

    private async Task<int> LinkAsync(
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
        return new RecordsChanged(
        [
            new RecordTypeChange(
                V4RecordTables.ModelOf(recordType), WriteOrigin.Live, [],
                await V4RecordTables.Of(recordType)!.LiveModelsAsync(db, shown, CancellationToken.None), [])
            {
                Hidden = readings ? [.. result.Hidden.Intersect(records.Select(r => r.RecordId))] : result.Hidden,
                Reannounced = true,
            },
        ]);
    }
}
