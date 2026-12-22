using Nocturne.Connectors.Core.Interfaces;
using Nocturne.Core.Models;

namespace Nocturne.Connectors.Nightscout.Services;

public partial class NightscoutConnectorServiceBase<TConfig>
{
    /// <summary>The vendor-state key the <see cref="KeptDose"/> list is stored under.</summary>
    private const string KeptDosesKey = "KeptDoses";

    /// <summary>
    ///     The resume-state key that is set while <see cref="KeptDosesKey"/> holds any. A sync has read the resume
    ///     state already, so one with no kept dose runs no statement to learn that. A cursor reset leaves it, since the
    ///     rows it speaks of stay.
    /// </summary>
    private const string KeptDosesStamp = "KeptDosesRecorded";

    /// <summary>
    ///     The vendor-state key of the last kept dose looked up, by its document's time and its id. The next sync that
    ///     cannot look up all of them starts after it, so one whose lookup fails each time does not hold a place.
    /// </summary>
    private const string KeptDoseLookupKey = "KeptDosesLookedUpThrough";

    /// <summary>
    ///     The most missing rows with a kept dose one sync looks up. The rest stay until a later sync
    ///     (<see cref="KeptDosesToLookUpAsync"/>).
    /// </summary>
    internal const int KeptDoseLookupsPerSync = 3;

    /// <summary>
    ///     A stored row that keeps its dose because its document holds one that cannot be read
    ///     (<see cref="Treatment.UnreadDoses"/>). The row stays at its old time while the document can move, so the two
    ///     can be on different sides of a reconcile window. Nothing on the row says so.
    /// </summary>
    /// <param name="Id">The legacy id the row is stored under.</param>
    /// <param name="SourceId">The document's <c>_id</c> as the source served it.</param>
    /// <param name="StoredAt">The row's time.</param>
    /// <param name="DocumentAt">The document's time when it was last read.</param>
    private sealed record KeptDose(string Id, string SourceId, DateTime StoredAt, DateTime DocumentAt);

    private async Task<IReadOnlyList<KeptDose>> KnownKeptDosesAsync(CancellationToken cancellationToken) =>
        await ResumeStampAsync(KeptDosesStamp, cancellationToken) is null
            ? []
            : await VendorStateAsync<KeptDose[]>(KeptDosesKey, cancellationToken) ?? [];

    /// <summary>
    ///     The kept doses after this read, the oldest document first: those of the unread documents it served, and those
    ///     <paramref name="known"/> of documents it did not serve. One whose row and document are both older than
    ///     <see cref="WideningLimit"/> and than the partial window of now is left out: no full window starts earlier, and
    ///     the partial window of a scheduled sync only moves forward. A sync asked for from an earlier time can still
    ///     read back to such a row, which is then looked up only near its stored time, as any other.
    /// </summary>
    private async Task<IReadOnlyList<KeptDose>> KeptDosesAsync(
        IConnectorPublisher publisher, RecentRecords<Treatment> recent, IReadOnlyList<KeptDose> known, DateTime crawledFrom,
        CancellationToken cancellationToken)
    {
        if (known.Count == 0 && recent.WithUnreadDose.Count == 0)
            return [];

        var stored = recent.WithUnreadDose.Count == 0
            ? new Dictionary<Treatment, StoredTreatmentKey>()
            : await publisher.Treatments.GetKeptDosesAsync(
                ConnectorSource, [.. recent.WithUnreadDose.Select(u => u.Treatment)], cancellationToken);
        var kept = new List<KeptDose>();
        foreach (var (treatment, sourceId, at) in recent.WithUnreadDose)
        {
            if (stored.TryGetValue(treatment, out var row))
                kept.Add(new KeptDose(row.LegacyId, sourceId, row.At, at));
        }

        kept.AddRange(known.Where(k =>
            !recent.Served.ContainsKey(k.Id) && !recent.Served.ContainsKey(LegacyIdCase.Stored(k.SourceId)!)));

        var oldest = TimeBounds.Earlier(
            Clock.GetUtcNow().UtcDateTime - WideningLimit, RecentWindowStart(crawledFrom));
        return
        [
            .. kept.DistinctBy(k => k.Id)
                .Where(k => TimeBounds.Later(k.StoredAt, k.DocumentAt) >= oldest)
                .OrderBy(k => k.DocumentAt).ThenBy(k => k.Id, StringComparer.Ordinal),
        ];
    }

    /// <summary>
    ///     Stores <paramref name="kept"/> in place of <paramref name="known"/> when they differ. The list is written
    ///     before its stamp and the stamp removed before the list, so a stamp never stands for a list not written.
    /// </summary>
    private async Task RecordKeptDosesAsync(
        IReadOnlyList<KeptDose> known, IReadOnlyList<KeptDose> kept, CancellationToken cancellationToken)
    {
        if (kept.SequenceEqual(known))
            return;

        if (kept.Count == 0)
        {
            await SetResumeStampAsync(KeptDosesStamp, null, cancellationToken);
            await SetVendorStateAsync<KeptDose[]>(KeptDosesKey, null, cancellationToken);
            await SetVendorStateAsync<StoredTreatmentKey>(KeptDoseLookupKey, null, cancellationToken);
            return;
        }

        await SetVendorStateAsync(KeptDosesKey, kept.ToArray(), cancellationToken);
        if (known.Count == 0)
            await SetResumeStampAsync(KeptDosesStamp, Clock.GetUtcNow().UtcDateTime, cancellationToken);
    }

    /// <summary>
    ///     Which of <paramref name="missing"/> this sync looks up: at most <see cref="KeptDoseLookupsPerSync"/>, in the
    ///     order <see cref="KeptDosesAsync"/> gives, going round from the last one looked up. One whose id shape
    ///     <paramref name="present"/> has no canary of cannot be confirmed gone
    ///     (<see cref="ConfirmGoneByShapeAsync"/>), so it stays and takes no place.
    /// </summary>
    private async Task<IReadOnlyList<KeptDose>> KeptDosesToLookUpAsync(
        IReadOnlyCollection<KeptDose> missing, IReadOnlyCollection<(string Id, DateTime At)> present,
        CancellationToken cancellationToken)
    {
        var shapes = present.Select(p => MongoObjectId.IsObjectIdAnyCase(p.Id)).ToHashSet();
        var decidable = missing.Where(k => shapes.Contains(MongoObjectId.IsObjectIdAnyCase(k.Id))).ToList();
        if (decidable.Count <= KeptDoseLookupsPerSync)
            return decidable;

        var last = await VendorStateAsync<StoredTreatmentKey>(KeptDoseLookupKey, cancellationToken);
        bool IsAfterLast(KeptDose dose) => last is null || dose.DocumentAt > last.At
            || (dose.DocumentAt == last.At && string.CompareOrdinal(dose.Id, last.LegacyId) > 0);
        var asked = decidable.OrderByDescending(IsAfterLast).Take(KeptDoseLookupsPerSync).ToList();
        await SetVendorStateAsync(
            KeptDoseLookupKey, new StoredTreatmentKey(asked[^1].Id, asked[^1].DocumentAt), cancellationToken);
        return asked;
    }

    /// <summary>
    ///     Whether the source still holds the document of <paramref name="dose"/>, at whatever time. A find by
    ///     <c>_id</c> is indexed and skips Nightscout's default date window. A plain one matches an ObjectId on every
    ///     release and <c>[$in]</c> a string, except a 24-hex string on 15.0.7 and 15.0.8, which only the read around
    ///     the document's last known time finds (<see cref="ReadAroundAsync"/>). A source that ignores the filter
    ///     serves other documents, which counts as held.
    /// </summary>
    private async Task<bool> KeptDocumentHeldAsync(GoneUpstream gone, KeptDose dose, CancellationToken cancellationToken)
    {
        const string operation = "LookUpKeptDose";
        const string url = "/api/v1/treatments.json?count=1";
        return (MongoObjectId.IsObjectIdAnyCase(dose.SourceId)
                && await AnyAsync($"{url}&find[_id]={Uri.EscapeDataString(dose.SourceId)}", operation, cancellationToken))
            || await AnyAsync(
                url + string.Concat(LegacyIdCase.UpstreamForms(dose.SourceId)
                    .Select((form, i) => $"&find[_id][$in][{i}]={Uri.EscapeDataString(form)}")),
                operation, cancellationToken)
            || await gone.FoundAroundAsync(dose.SourceId, dose.DocumentAt, cancellationToken);
    }
}
