using Microsoft.Extensions.Logging;
using Nocturne.Connectors.Core.Services;
using Nocturne.Connectors.Core.Utilities;
using Nocturne.Core.Models;

namespace Nocturne.Connectors.Nightscout.Services;

public partial class NightscoutConnectorServiceBase<TConfig>
{
    /// <summary>
    ///     The vendor-state key holding the last closed span a sync read again, as
    ///     <see cref="OpenSpanRecheckKey"/> does for the open ones.
    /// </summary>
    private const string ClosedSpanRecheckKey = "ClosedSpansRecheckedThrough";

    /// <summary>The most closed spans one sync reads again, beside the open ones.</summary>
    internal const int ClosedSpansPerSync = MaxLookupsPerSync;

    /// <summary>
    ///     How far back a closed span is read again. Without a limit a pass over a history of years would take days,
    ///     and an edit to a recent span would wait for the end of it.
    /// </summary>
    internal static readonly TimeSpan ClosedSpansFollowedFor = TimeSpan.FromDays(7);

    /// <summary>
    ///     Reads again by id the overrides and temporary targets that have an end and start before the window a full
    ///     reconcile covers, so an uploader that changes the duration of one later is followed. Each is read once in
    ///     <see cref="LookUpAgainAfter"/>, and published under the recent publish's rule, which writes only what the
    ///     source changed and deletes what it marked invalid. One the source does not return is left as stored.
    /// </summary>
    /// <param name="recent">What the crawl's read returned, whose records are published already.</param>
    /// <returns>How many treatments were written, and whether the publish succeeded.</returns>
    private async Task<PagedCrawlOutcome> RecheckClosedSpansAsync(
        RecentRecords<Treatment>? recent, TConfig config, CancellationToken cancellationToken)
    {
        if (Publisher is not { IsAvailable: true } publisher)
            return new PagedCrawlOutcome(0, true);

        var now = Clock.GetUtcNow().UtcDateTime;
        var before = now - TreatmentsFullReconcileWindow;
        Task<IReadOnlyList<StoredTreatmentKey>> PageAsync(StoredTreatmentKey? from) => publisher.Treatments.GetClosedSpanTreatmentsAsync(
            ConnectorSource, now - ClosedSpansFollowedFor, before, from, ClosedSpansPerSync, cancellationToken);

        var after = await VendorStateAsync<StoredTreatmentKey>(ClosedSpanRecheckKey, cancellationToken);
        var closed = await PageAsync(after);
        if (closed.Count == 0 && after is not null)
            closed = await PageAsync(null);

        var due = closed
            .Where(span => recent?.Served.ContainsKey(LegacyIdCase.Stored(span.LegacyId)!) != true
                && !LookedUpRecently(span.LegacyId, now))
            .OrderBy(span => LookedUpRecently(LookupFailed(span.LegacyId), now))
            .ToList();
        var written = 0;
        if (due.Count > 0)
        {
            if (await ReadClosedSpansAsync(due, recent, cancellationToken) is not (var found, var left))
                return new PagedCrawlOutcome(0, true);

            var published = await PublishRecentAsync(found, config, cancellationToken);
            if (!published.Success)
                return published;

            written = published.Count;
            foreach (var span in due.Except(left))
                _lookups.Remember(LookupSource, span.LegacyId, now + LookUpAgainAfter);
        }

        var next = closed.Count < ClosedSpansPerSync ? null : closed[^1];
        if (next != after)
            await SetVendorStateAsync(ClosedSpanRecheckKey, next, cancellationToken);
        return new PagedCrawlOutcome(written, true);
    }

    /// <summary>
    ///     The documents the source holds for <paramref name="due"/>, one per <c>_id</c>, less the copies that do not
    ///     apply (<see cref="IdentifierCopies"/>) and those with no time that can be read, which a publish would date now.
    /// </summary>
    /// <returns>
    ///     The documents, and the spans left for a later sync: those whose lookup failed, and all but
    ///     <see cref="FewMissing"/> of those to be asked for by their client keys. Null when the read of all failed.
    /// </returns>
    private async Task<(List<Treatment> Found, IReadOnlyList<StoredTreatmentKey> Left)?> ReadClosedSpansAsync(
        IReadOnlyList<StoredTreatmentKey> due, RecentRecords<Treatment>? recent, CancellationToken cancellationToken)
    {
        var found = new List<Treatment>();
        var copies = new IdentifierCopies();
        var unreadable = new List<string>();
        void Take(Served<Treatment> served)
        {
            found.AddRange(served.Documents);
            copies.Read(served.Documents);
            foreach (var document in served.Unreadable)
            {
                copies.Serve(UpstreamText.Of(document, "_id"));
                unreadable.AddRange(due.Select(span => span.LegacyId).Where(id => MayBe(document, id)));
            }
        }

        bool Found(StoredTreatmentKey span) =>
            unreadable.Contains(span.LegacyId) || found.Any(t => Names(t, span.LegacyId));

        var failed = new HashSet<string>(StringComparer.Ordinal);
        List<StoredTreatmentKey> unresolved;
        try
        {
            await ReadOpenSpansAsync(due, Take, Found, failed, cancellationToken);

            unresolved = [.. due.Where(span => !Found(span))];
            foreach (var span in unresolved.Take(FewMissing))
                await TryLookUpSpanAsync(
                    span.LegacyId, failed,
                    async () => Take(await FindTreatmentByClientKeysAsync(span.LegacyId, span.At, cancellationToken)),
                    cancellationToken);
        }
        catch (Exception ex) when (ConnectorFaults.IsSourceFailure(ex, cancellationToken))
        {
            _logger.LogWarning(ex,
                "[{ConnectorSource}] Reading closed overrides and temporary targets again failed; reading them next sync",
                ConnectorSource);
            return null;
        }

        var named = found
            .Where(t => t.Id is { Length: > 0 } && TreatmentTime(t) is not null
                && due.Any(span => Names(t, span.LegacyId))
                && !copies.Shadows(t) && recent?.Copies?.Shadows(t) != true)
            .DistinctBy(t => LegacyIdCase.Stored(t.Id))
            .ToList();
        named.ForEach(StampSource);
        return (named, [.. unresolved.Where((span, i) => i >= FewMissing || (failed.Contains(span.LegacyId) && !Found(span)))]);
    }
}
