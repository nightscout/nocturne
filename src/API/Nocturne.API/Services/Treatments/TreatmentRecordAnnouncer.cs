using Nocturne.API.Services.Realtime;
using Nocturne.Core.Contracts.Events;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Models;
using Nocturne.Core.Models.V4;
using Nocturne.Infrastructure.Data;

namespace Nocturne.API.Services.Treatments;

/// <summary>
/// Tells the clients of the legacy <c>treatments</c> collection of the records a write stored or deleted without a
/// writer that tells of it (<see cref="TreatmentTelling"/>): a V4 create, a connector that writes V4 records, a tracker.
/// They are told what reads serve once the write has committed.
/// </summary>
/// <remarks>
/// <para>
/// A connector's sync is told of by its <see cref="CurrentTreatments"/> alone, and also when it is a
/// <see cref="WriteOrigin.Backfill"/>: the first sync after the data of a source was deleted gives clients back what is
/// in force. No other backfill is told of.
/// </para>
/// <para>
/// The clients are told through <see cref="IDataEventSink{T}.OnServedChangedAsync"/>, so this gives write-back no call.
/// The services are resolved when a write is told of, as the reads go through the repositories that publish to this
/// subscriber.
/// </para>
/// </remarks>
internal sealed class TreatmentRecordAnnouncer(
    IServiceProvider services, TreatmentTelling telling, TimeProvider clock, ILogger<TreatmentRecordAnnouncer> logger)
    : IRecordChangeSubscriber
{
    public RecordChangeStage Stage => RecordChangeStage.Announce;

    /// <remarks>
    /// The write has committed, so the reads are uncancellable, and one that fails is only logged: clients then hold
    /// what they held until their next read.
    /// </remarks>
    public async Task OnChangedAsync(RecordsChanged batch, CancellationToken ct)
    {
        if (telling.IsByTheWriter)
            return;

        List<RecordTypeChange> changes =
        [
            .. batch.Changes.Where(change => (change.Origin == WriteOrigin.Live || telling.IsOfASync)
                && (LegacyTreatmentTables.Models.Contains(change.RecordType) || change.Regrouped.Count > 0)),
        ];
        if (changes.Count > 0 && !telling.Holds(() => TellOfAsync(changes)))
            await TellOfAsync(changes);
    }

    private async Task TellOfAsync(IReadOnlyList<RecordTypeChange> changes)
    {
        foreach (var change in changes)
        {
            try
            {
                var written = OfServedRecords(change);
                if (telling.IsOfASync)
                    written = await OfCurrentTreatmentsAsync(written);
                if (written.HasRecords || written.Separated.Count + written.Regrouped.Count > 0 || written.Vacated.OfType<StateSpan>().Any())
                    await TellAsync(written);
            }
            catch (Exception ex) when (StoreFailure.Is(ex))
            {
                logger.LogWarning(ex, "Clients are not told of a write of {RecordType} records, which could not be read", change.RecordType.Name);
            }
        }
    }

    /// <summary>
    /// <paramref name="change"/> without the records no treatment is served from, and those it did not write: a stored
    /// record it only shows again is told of with the group or the delete that shows it, and a span another one ended is
    /// told of by <see cref="SettledSpanTreatments"/>.
    /// </summary>
    private static RecordTypeChange OfServedRecords(RecordTypeChange change)
    {
        var stored = change.Updated.OfType<StateSpan>().Select(span => span.RecordId).ToHashSet();
        return Only(change, IsServed) with
        {
            // A span moved to another category is published as deleted in its old one, and is stored under the same row.
            Deleted = [.. change.Deleted.Where(record => IsServed(record) && !(record is StateSpan span && stored.Contains(span.RecordId)))],
            Vacated =
            [
                .. change.Vacated,
                .. change.Deleted.OfType<StateSpan>().Where(span => IsServed(span) && stored.Contains(span.RecordId)),
            ],
            Updated = change.Reannounced
                ? []
                : [.. change.Updated.Where(record => IsServed(record) && !(HiddenTreatmentCopies.RowOf(record) is { } row && change.Settled.Contains(row)))],
        };
    }

    private static bool IsServed(object record) => record switch
    {
        BasalInjection => false,
        StateSpan span => LegacyTreatmentTables.ServesStateSpan(span),
        DeviceEvent { IsInferred: true } => false,
        ProfileActivation { LegacyId: null } => false,
        _ => true,
    };

    /// <summary>What <paramref name="change"/> did to the records <paramref name="holds"/> picks.</summary>
    private static RecordTypeChange Only(RecordTypeChange change, Func<object, bool> holds)
    {
        var left = change.Created.Concat(change.Updated).Concat(change.Deleted).Where(record => !holds(record))
            .Select(HiddenTreatmentCopies.RowOf).OfType<Guid>().ToHashSet();
        List<object> created = [.. change.Created.Where(holds)], updated = [.. change.Updated.Where(holds)], deleted = [.. change.Deleted.Where(holds)];
        var any = created.Count + updated.Count + deleted.Count > 0;
        return change with
        {
            Created = created,
            Updated = updated,
            Deleted = deleted,
            Separated = [.. change.Separated.Where(holds)],
            Hidden = any ? [.. change.Hidden.Where(row => !left.Contains(row))] : [],
            Outranked = any ? [.. change.Outranked.Where(row => !left.Contains(row))] : [],
            Joined = [.. change.Joined.Where(row => !left.Contains(row))],
            Vacated = [.. change.Vacated.Where(record => HiddenTreatmentCopies.RowOf(record) is not { } row || !left.Contains(row))],
        };
    }

    /// <summary>What <paramref name="change"/> did to <see cref="CurrentTreatments"/>, as they are or were before it.</summary>
    private async Task<RecordTypeChange> OfCurrentTreatmentsAsync(RecordTypeChange change)
    {
        var now = clock.GetUtcNow().UtcDateTime;
        var before = change.Vacated.ToLookup(HiddenTreatmentCopies.RowOf);
        bool IsCurrent(object record) =>
            CurrentTreatments.Holds(record, now) || before[HiddenTreatmentCopies.RowOf(record)].Any(was => CurrentTreatments.Holds(was, now));

        var latest = new HashSet<object>(ReferenceEqualityComparer.Instance);
        var older = change.Created.Concat(change.Updated).Concat(change.Deleted).Where(record => !IsCurrent(record))
            .Where(record => CurrentTreatments.TypeOf(record) is not null)
            .GroupBy(record => CurrentTreatments.TypeOf(record)!);
        foreach (var ofType in older)
        {
            var newest = ofType.MaxBy(record => ((IV4Record)record).Mills)!;
            if (await IsLatestAsync(ofType.Key, ((IV4Record)newest).Mills, now))
                latest.Add(newest);
        }

        var told = Only(change, record => IsCurrent(record) || latest.Contains(record));
        var rows = told.Updated.Select(HiddenTreatmentCopies.RowOf).ToHashSet();
        return told with
        {
            Regrouped = [.. change.Regrouped.Where(record => record.Timestamp >= now - CurrentTreatments.Window || rows.Contains(record.Id))],
        };
    }

    private Task<bool> IsLatestAsync(string eventType, long mills, DateTime now)
    {
        var from = now - CurrentTreatments.LatestOf.First(latest => latest.EventType == eventType).Within;
        return Rows.ReadAsync(async projection =>
            mills >= from.ToMills()
            && (await projection.GetLatestProjectedTreatmentAsync(eventType, from.ToMills(), now.ToMills(), CancellationToken.None) is not { } stored
                || stored.Mills <= mills));
    }

    private Task TellAsync(RecordTypeChange change) => Rows.TellOfAsync(change, telling.SyncBegan);

    private ServedRowChanges Rows => services.GetRequiredService<ServedRowChanges>();
}
