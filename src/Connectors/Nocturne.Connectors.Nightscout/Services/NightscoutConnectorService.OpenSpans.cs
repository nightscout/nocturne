using System.Text.Json;
using Microsoft.Extensions.Logging;
using Nocturne.Connectors.Core.Interfaces;
using Nocturne.Connectors.Core.Services;
using Nocturne.Connectors.Core.Utilities;
using Nocturne.Core.Models;

namespace Nocturne.Connectors.Nightscout.Services;

public partial class NightscoutConnectorServiceBase<TConfig>
{
    /// <summary>
    ///     The vendor-state key holding the last open span a sync read again, so the next sync goes on
    ///     from the one after it.
    /// </summary>
    private const string OpenSpanRecheckKey = "OpenSpansRecheckedThrough";

    // A sync can fall between Trio deleting an override and reposting its final duration.
    private const string PendingTrioStartsKey = "PendingTrioStarts";
    private sealed record PendingStart(DateTime At, DateTime Until);

    /// <summary>The most open spans one sync reads again, and so the most it looks up by <c>_id</c>.</summary>
    internal const int OpenSpansPerSync = MaxLookupsPerSync;

    /// <summary>
    ///     How soon a span with no end that started within <see cref="RecentlyStarted"/> is read again
    ///     once found still open, in place of <see cref="LookUpAgainAfter"/>: it is the override in force
    ///     now, the one an uploader is likeliest to end next.
    /// </summary>
    private static TimeSpan RunningLookUpAgainAfter => FullReconcileEvery;

    private static readonly TimeSpan RecentlyStarted = TimeSpan.FromDays(1);

    /// <summary>
    ///     Loop ends an override by editing it in place. Trio reposts it at the same start under a new id.
    ///     Beyond the crawl window, recheck finite Trio overrides each sync through one reconcile
    ///     interval after expiry to catch offline cancellations. Throttle other spans by last lookup.
    ///     Publish ended spans as a crawl would, since recent reconciliation skips rows without a fingerprint.
    /// </summary>
    /// <param name="recent">
    ///     What the crawl's read returned, a source of ids known to be present for
    ///     <see cref="ConfirmGoneByShapeAsync"/>.
    /// </param>
    /// <returns>How many treatments were published, and whether the publish succeeded.</returns>
    private async Task<PagedCrawlOutcome> RecheckOpenSpansAsync(
        RecentRecords<Treatment>? recent, TConfig config, CancellationToken cancellationToken)
    {
        if (Publisher is not { IsAvailable: true } publisher)
            return new PagedCrawlOutcome(0, true);

        var after = await VendorStateAsync<StoredTreatmentKey>(OpenSpanRecheckKey, cancellationToken);
        var open = await publisher.Treatments.GetOpenSpanTreatmentsAsync(ConnectorSource, after, OpenSpansPerSync, cancellationToken);
        if (open.Count == 0 && after is not null)
            open = await publisher.Treatments.GetOpenSpanTreatmentsAsync(ConnectorSource, null, OpenSpansPerSync, cancellationToken);
        var pending = await VendorStateAsync<PendingStart[]>(PendingTrioStartsKey, cancellationToken) ?? [];
        if (open.Count == 0 && pending.Length == 0)
            return new PagedCrawlOutcome(0, true);

        var now = Clock.GetUtcNow().UtcDateTime;
        bool RecheckTrio(StoredTreatmentKey span) => span.Trio && span.End > now - FullReconcileEvery;
        var due = open
            .Where(span => !span.Trio || span.End is null || recent is null || span.At < recent.WindowStart)
            .Where(span => RecheckTrio(span) || !LookedUpRecently(span.LegacyId, now))
            .ToList();
        var replacements = new Dictionary<DateTime, List<Treatment>>();
        var found = new List<Treatment>();
        var gone = new HashSet<string>(StringComparer.Ordinal);
        // A span whose document could not be read is held by the source, so it is neither ended nor deleted.
        var unreadable = new List<JsonElement>();
        var held = new HashSet<string>(StringComparer.Ordinal);
        void Take(Served<Treatment> served)
        {
            found.AddRange(served.Documents);
            unreadable.AddRange(served.Unreadable);
            held.UnionWith(due.Select(span => span.LegacyId).Where(id => served.Unreadable.Any(d => MayBe(d, id))));
        }

        bool Found(StoredTreatmentKey span) => held.Contains(span.LegacyId) || found.Any(t => Names(t, span.LegacyId));
        try
        {
            if (due.Count > 0)
                await ReadOpenSpansAsync(due, Take, Found, cancellationToken);

            var unresolved = due.Where(span => !Found(span)).ToList();
            if (unresolved.Count > FewMissing)
            {
                _logger.LogWarning(
                    "[{ConnectorSource}] {Missing} open overrides and temporary targets are missing from the source; looking none up and deleting none",
                    ConnectorSource, unresolved.Count);
            }
            else
            {
                foreach (var span in unresolved)
                    Take(await FindTreatmentByClientKeysAsync(span.LegacyId, span.At, cancellationToken));

                var missing = due.Where(span => !Found(span)).ToList();
                var present = due
                    .Where(span => found.Any(t => Names(t, span.LegacyId)))
                    .Select(span => (span.LegacyId, span.At))
                    .Concat(recent?.Served.Select(s => (s.Key, s.Value)) ?? []);
                var confirmed = await ConfirmGoneByShapeAsync(
                    "treatments",
                    missing.Select(span => (span.LegacyId, span.At)),
                    present,
                    TreatmentExistsUpstreamAsync,
                    async (id, at, ct) =>
                    {
                        List<Treatment>? trio = missing.Any(s => s.LegacyId == id && s.Trio) ? [] : null;
                        var (copies, mayHold) = await ReadAroundAsync(id, at, ct, trio);
                        if (trio is not null)
                            replacements[at] = trio;
                        found.AddRange(copies);
                        if (mayHold)
                            held.Add(id);
                        return copies.Count > 0 || mayHold;
                    },
                    cancellationToken,
                    async (ids, ct) =>
                    {
                        var hex = missing.Where(s => ids.Contains(s.LegacyId) && MongoObjectId.IsObjectIdAnyCase(s.LegacyId)).ToList();
                        var asked = hex.Where(s => !LookedUpRecently(NotCompared(s.LegacyId), now)).ToList();
                        if (recent is null || asked.Count == 0)
                            return hex.Where(s => !asked.Contains(s)).Select(s => s.LegacyId);

                        try
                        {
                            return await HidesAnyOfAsync<Treatment>(
                                "treatments", [.. asked.Select(s => NotCompared(s.LegacyId))], Nearest(recent.ServedObjectIds, asked.Select(s => s.At)), ct)
                                ? hex.Select(s => s.LegacyId)
                                : hex.Except(asked).Select(s => s.LegacyId);
                        }
                        catch (Exception ex) when (ConnectorFaults.IsSourceFailure(ex, ct))
                        {
                            // Not shown gone. The ends of the other spans, read already, must still be published.
                            _logger.LogWarning(ex,
                                "[{ConnectorSource}] Comparing the ids of open overrides and temporary targets failed; keeping those not found",
                                ConnectorSource);
                            return hex.Select(s => s.LegacyId);
                        }
                    });
                if (confirmed is null)
                    return new PagedCrawlOutcome(0, true);

                gone = confirmed;
            }
        }
        catch (Exception ex) when (ConnectorFaults.IsSourceFailure(ex, cancellationToken))
        {
            _logger.LogWarning(ex,
                "[{ConnectorSource}] Reading open overrides and temporary targets again failed; reading them next sync",
                ConnectorSource);
            return new PagedCrawlOutcome(0, true);
        }

        var named = found
            .Where(t => due.Any(span => Names(t, span.LegacyId)))
            .GroupBy(t => t.Id)
            .SelectMany(copies => copies.Key is null ? copies : copies.Take(1))
            .ToList();
        var live = named.Where(t => t.IsValid != false).ToList();
        foreach (var span in due.Where(span => !held.Contains(span.LegacyId) && named.Any(t => Names(t, span.LegacyId)) && !live.Any(t => Names(t, span.LegacyId))))
            gone.Add(span.LegacyId);

        // A hard delete already had a range read. An invalidated override or delayed repost still needs one.
        var starts = due.Where(s => s.Trio && gone.Contains(s.LegacyId))
            .Select(s => new PendingStart(s.At, now + FullReconcileEvery))
            .Concat(pending).DistinctBy(s => s.At);
        var reposts = new List<Treatment>();
        var retry = new List<PendingStart>();
        foreach (var start in starts)
        {
            if (!replacements.TryGetValue(start.At, out var matches))
                matches = await ReadTrioRepostsAsync(start.At, cancellationToken);

            reposts.AddRange(matches);
            if (matches.Count == 0 && start.Until > now && retry.Count < FewMissing)
                retry.Add(start);
        }

        var ended = live.Where(t => t.Duration is > 0 && !due.Any(s => s.Trio && Names(t, s.LegacyId)
                && (s.End - s.At)?.TotalMilliseconds == (long)(t.Duration.Value * 60 * 1000)))
            .Concat(reposts)
            .GroupBy(t => t.Id)
            .SelectMany(copies => copies.Key is null ? copies : copies.Take(1))
            .ToList();
        // No find by _id reaches a string 24-hex _id an older release stored (ReadAroundAsync), so the copy found
        // by its identifier would be published after the crawl or the recheck served the _id copy, ended or not.
        var copies = new IdentifierCopies();
        copies.Read(recent?.Records ?? []);
        copies.Read(found);
        copies.Read(reposts);
        foreach (var document in unreadable)
            copies.Serve(UpstreamText.Of(document, "_id"));
        ended = [.. ended.Where(t => !copies.Shadows(t) && recent?.Copies?.Shadows(t) != true)];

        if (ended.Count > 0)
        {
            foreach (var treatment in ended)
                treatment.DataSource = ConnectorSource;
            if (!await PublishByRouteAsync(ended, config, cancellationToken))
                return new PagedCrawlOutcome(0, false);
        }

        if (!pending.SequenceEqual(retry))
            await SetVendorStateAsync(PendingTrioStartsKey, retry.Count > 0 ? retry.ToArray() : null, cancellationToken);

        if (gone.Count > 0)
        {
            var deleted = await publisher.Treatments.DeleteTreatmentsAsync(ConnectorSource, gone, cancellationToken);
            _logger.LogInformation(
                "[{ConnectorSource}] Deleted {Records} records of {Treatments} open overrides and temporary targets the source deleted",
                ConnectorSource, deleted, gone.Count);
        }

        foreach (var span in due.Where(span => !RecheckTrio(span) && !gone.Contains(span.LegacyId)))
        {
            var runningNow = span.Running && now - span.At < RecentlyStarted
                && live.Any(t => Names(t, span.LegacyId) && t.Duration is not > 0);
            _lookups.Remember(LookupSource, span.LegacyId, now + (runningNow ? RunningLookUpAgainAfter : LookUpAgainAfter));
        }

        await SetVendorStateAsync<StoredTreatmentKey>(
            OpenSpanRecheckKey, open.Count < OpenSpansPerSync ? null : open[^1], cancellationToken);
        return new PagedCrawlOutcome(ended.Count, true);
    }

    private async Task<List<Treatment>> ReadTrioRepostsAsync(DateTime at, CancellationToken ct)
    {
        var matches = new List<Treatment>();
        try
        {
            await ReadAroundAsync(null, at, ct, matches);
            return matches;
        }
        catch (Exception ex) when (ConnectorFaults.IsSourceFailure(ex, ct) && !ConnectorFaults.IsFinalRefusal(ex))
        {
            _logger.LogWarning(ex, "[{ConnectorSource}] Could not check for a reposted Trio override", ConnectorSource);
            return [];
        }
    }

    /// <summary>
    ///     Whether <paramref name="document"/> is the one a row stored under
    ///     <paramref name="legacyId"/> came from: by its <c>_id</c>, a treatment's uploader <c>id</c>, or the
    ///     <c>identifier</c> write-back gave it (<see cref="TreatmentExistsUpstreamAsync"/>).
    /// </summary>
    private static bool Names(ProcessableDocumentBase document, string legacyId) =>
        LegacyIdCase.NamesUpstream(document.Id, legacyId)
        || (document is Treatment treatment && LegacyIdCase.NamesUpstream(TreatmentClientId.Of(treatment), legacyId))
        || (document.UpstreamIdentifier is { Length: > 0 } identifier
            && (LegacyIdCase.NamesUpstream(identifier, legacyId) || identifier == MongoObjectId.Coerce(legacyId)));

    /// <summary>
    ///     Whether <paramref name="treatment"/> names <paramref name="legacyId"/> only by a form of it that the store
    ///     cannot turn back without the time of the row: the hash of an id that is neither an ObjectId nor a uuid, or a
    ///     uuid prefix that is not <see cref="MongoObjectId.IsGuidPrefixShaped"/>.
    /// </summary>
    private static bool NamesByHash(Treatment treatment, string legacyId) =>
        treatment.UpstreamIdentifier is { Length: > 0 } identifier
        && identifier == MongoObjectId.Coerce(legacyId)
        && !LegacyIdCase.NamesUpstream(identifier, legacyId)
        && !LegacyIdCase.NamesUpstream(treatment.Id, legacyId)
        && !LegacyIdCase.NamesUpstream(TreatmentClientId.Of(treatment), legacyId)
        && !(LegacyIdCase.IsUuidShaped(legacyId) && MongoObjectId.IsGuidPrefixShaped(identifier));

    /// <summary>
    ///     <see cref="Names"/>, or an <c>_id</c> that differs from <paramref name="legacyId"/> in case alone. Such a
    ///     document shows the source holds the record, but published it would be stored beside the row.
    /// </summary>
    private static bool NamesInAnyCase(ProcessableDocumentBase document, string legacyId) =>
        Names(document, legacyId) || string.Equals(document.Id, legacyId, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    ///     The documents behind <paramref name="open"/> that a find by <c>_id</c> returns: first all in
    ///     one read by <c>find[_id][$in]</c>, which skips Nightscout's default four-day window and
    ///     matches a string <c>_id</c> on every release but an ObjectId only from 15.0.7, then each
    ///     ObjectId-shaped span that read did not find by a plain <c>find[_id]</c>, which matches an
    ///     ObjectId on every release. A read that fails throws.
    /// </summary>
    /// <param name="open">The spans to read again.</param>
    /// <param name="take">Takes what each read served.</param>
    /// <param name="found">Whether what was taken so far answers a span.</param>
    /// <param name="cancellationToken">Cancels the reads.</param>
    private async Task ReadOpenSpansAsync(
        IReadOnlyList<StoredTreatmentKey> open, Action<Served<Treatment>> take, Func<StoredTreatmentKey, bool> found,
        CancellationToken cancellationToken)
    {
        var url = $"/api/v1/treatments.json?count={Math.Max(_currentConfig.MaxCount, open.Count)}"
                  + string.Concat(open.SelectMany(span => LegacyIdCase.UpstreamForms(span.LegacyId))
                      .Select((form, i) => $"&find[_id][$in][{i}]={Uri.EscapeDataString(form)}"));
        take(await FetchDocumentsAsync<Treatment>(url, "FetchOpenSpans", cancellationToken));

        foreach (var span in open.Where(span => MongoObjectId.IsObjectIdAnyCase(span.LegacyId) && !found(span)))
            take(await FindTreatmentByObjectIdAsync(span.LegacyId, cancellationToken));
    }

    /// <summary>
    ///     The documents with a <c>created_at</c> within <see cref="ReconcileReadMargin"/> of
    ///     <paramref name="at"/> that name <paramref name="legacyId"/>, by <c>_id</c> in either case,
    ///     <c>id</c> or <c>identifier</c>. A miss is confirmed this way because 15.0.7 and 15.0.8 cast a
    ///     24-hex value in every find by <c>_id</c>, so they cannot find a document an older release stored
    ///     under a string 24-hex <c>_id</c>. When checking a Trio deletion, also gather the
    ///     valid overrides posted at exactly that start in <paramref name="trio"/>.
    /// </summary>
    /// <returns>The documents, and whether one that could not be read may be another.</returns>
    private async Task<(List<Treatment> Copies, bool MayHold)> ReadAroundAsync(
        string? legacyId, DateTime at, CancellationToken cancellationToken, List<Treatment>? trio = null)
    {
        var copies = new List<Treatment>();
        var unreadable = new UnreadableAround();
        await foreach (var page in FetchCreatedAtPagesAsync<Treatment>(
            at - ReconcileReadMargin, at + ReconcileReadMargin, "treatments", t => t.CreatedAt,
            "ConfirmTreatmentGone", cancellationToken, unreadable.Take))
        {
            if (legacyId is not null)
                copies.AddRange(page.Where(t => NamesInAnyCase(t, legacyId)));
            trio?.AddRange(page.Where(t => t.Id is { Length: > 0 } && t.IsValid != false
                && t.IsTrioExercise() && TreatmentTime(t) == at));
        }

        return (copies, legacyId is not null && unreadable.MayHold(legacyId));
    }
}
