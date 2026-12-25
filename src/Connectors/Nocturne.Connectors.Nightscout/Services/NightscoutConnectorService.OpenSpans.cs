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

    /// <summary>The vendor-state key holding the open spans that wait to be found gone once more (<see cref="MissingSpan"/>).</summary>
    private const string MissingSpansKey = "OpenSpansMissing";

    /// <summary>
    ///     An open span found gone while more than <see cref="FewMissing"/> were missing, which can be a source that
    ///     answers short for a time. It is deleted once it is found gone <see cref="TimesGone"/> times, each
    ///     <see cref="LookUpAgainAfter"/> or more after the last.
    /// </summary>
    /// <param name="Id">The legacy id of the span.</param>
    /// <param name="Start">When the span starts.</param>
    /// <param name="At">When it was last found gone.</param>
    /// <param name="Times">How often it was.</param>
    private sealed record MissingSpan(string Id, DateTime Start, DateTime At, int Times);

    private const int TimesGone = 3;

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
    ///     A span without an end is published as a crawl would, since recent reconciliation skips rows without a
    ///     fingerprint. One with an end can have it from a person, so it follows the recent publish's rule, which
    ///     writes only what the source changed (<see cref="FollowsChangesAlone"/>).
    /// </summary>
    /// <remarks>A lookup that fails leaves only its own span for a later sync (<see cref="TryLookUpSpanAsync"/>).</remarks>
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
        {
            after = null;
            open = await publisher.Treatments.GetOpenSpanTreatmentsAsync(ConnectorSource, null, OpenSpansPerSync, cancellationToken);
        }

        var pending = await VendorStateAsync<PendingStart[]>(PendingTrioStartsKey, cancellationToken) ?? [];
        var waited = await VendorStateAsync<MissingSpan[]>(MissingSpansKey, cancellationToken) ?? [];
        if (open.Count == 0 && pending.Length == 0 && waited.Length == 0)
            return new PagedCrawlOutcome(0, true);

        var now = Clock.GetUtcNow().UtcDateTime;
        bool RecheckTrio(StoredTreatmentKey span) => span.Trio && span.End > now - FullReconcileEvery;
        var last = open.Count < OpenSpansPerSync ? null : open[^1];
        // One the page reaches past and does not hold is open no longer: a person ended or deleted it here.
        bool Closed(MissingSpan span) => !(span.Start <= after?.At) && !(span.Start >= last?.At) && open.All(o => o.LegacyId != span.Id);
        var waiting = waited
            .Where(m => m.At > now - WideningLimit && !Closed(m))
            .ToDictionary(m => m.Id, StringComparer.Ordinal);
        var due = open
            .Where(span => !span.Trio || span.End is null || recent is null || span.At < recent.WindowStart)
            .Where(span => waiting.TryGetValue(span.LegacyId, out var missing)
                ? now > missing.At + LookUpAgainAfter && !LookedUpRecently(span.LegacyId, now)
                : RecheckTrio(span) || !LookedUpRecently(span.LegacyId, now))
            .OrderBy(span => LookedUpRecently(LookupFailed(span.LegacyId), now))
            .ToList();
        var replacements = new Dictionary<DateTime, List<Treatment>>();
        var found = new List<Treatment>();
        var gone = new HashSet<string>(StringComparer.Ordinal);
        var failed = new HashSet<string>(StringComparer.Ordinal);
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
                await ReadOpenSpansAsync(due, Take, Found, failed, cancellationToken);

            foreach (var span in due.Where(span => !Found(span)).ToList())
                await TryLookUpSpanAsync(
                    span.LegacyId, failed,
                    async limited => Take(await FindTreatmentByClientKeysAsync(span.LegacyId, span.At, limited)),
                    cancellationToken);

            var missing = due.Where(span => !Found(span)).ToList();
            var present = due
                .Where(span => found.Any(t => Names(t, span.LegacyId)))
                .Select(span => (span.LegacyId, span.At))
                .Concat(recent?.Served.Select(s => (s.Key, s.Value)) ?? [])
                .Concat(open.Where(span => !missing.Contains(span) && LookedUpRecently(FoundOpen(span.LegacyId), now)).Select(span => (span.LegacyId, span.At)));
            var confirmed = await ConfirmGoneByShapeAsync(
                "treatments",
                missing.Where(span => !failed.Contains(span.LegacyId)).Select(span => (span.LegacyId, span.At)),
                present,
                TreatmentExistsUpstreamAsync,
                async (id, at, ct) =>
                {
                    List<Treatment>? trio = missing.Any(s => s.LegacyId == id && s.Trio) ? [] : null;
                    await TryLookUpSpanAsync(id, failed, async limited =>
                    {
                        var (copies, mayHold) = await ReadAroundAsync(id, at, limited, trio);
                        if (trio is not null)
                            replacements[at] = trio;
                        found.AddRange(copies);
                        if (copies.Count > 0 || mayHold)
                            held.Add(id);
                    }, ct);
                    return held.Contains(id) || failed.Contains(id);
                },
                cancellationToken,
                async (ids, ct) =>
                {
                    string[] asked = [.. ids.Where(id => !LookedUpRecently(RecheckCutOff(id), now))];
                    foreach (var id in ids.Except(asked))
                        LookupFailed(id, failed);
                    try
                    {
                        var moved = new List<ProcessableDocumentBase>();
                        await FindAtAnyDateAsync<Treatment>(
                            asked, moved, held, RecheckCutOff, ct,
                            (group, limited) => FindByStringIdAsync<Treatment>("treatments", group, limited, maxAttempts: 1));
                        found.AddRange(moved.Cast<Treatment>());
                    }
                    catch (Exception ex) when (ConnectorFaults.IsSourceFailure(ex, ct))
                    {
                        // Not shown gone. The ends of the other spans, read already, must still be published.
                        _logger.LogWarning(ex,
                            "[{ConnectorSource}] Looking open overrides and temporary targets up at any date failed; keeping those not found",
                            ConnectorSource);
                        foreach (var id in ids.Where(id => !held.Contains(id)))
                            LookupFailed(id, failed);
                    }

                    return held.Union(failed);
                });
            if (confirmed is null)
                missing.ForEach(span => LookupFailed(span.LegacyId, failed));

            var many = missing.Count + waiting.Keys.Count(id => !due.Any(span => span.LegacyId == id)) > FewMissing;
            foreach (var span in missing.Where(span => confirmed?.Contains(span.LegacyId) == true))
            {
                var times = (waiting.GetValueOrDefault(span.LegacyId)?.Times ?? 0) + 1;
                // A repost at its start shows that this one was replaced, so the source did not answer short.
                var replaced = span.Trio && replacements.GetValueOrDefault(span.At) is { Count: > 0 };
                if (replaced || times >= TimesGone || (times == 1 && !many))
                    gone.Add(span.LegacyId);
                else
                    waiting[span.LegacyId] = new MissingSpan(span.LegacyId, span.At, now, times);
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

        var ended = live.Where(SentDuration.Ends)
            .Concat(reposts)
            .GroupBy(t => t.Id)
            .SelectMany(copies => copies.Key is null ? copies : copies.Take(1))
            .ToList();
        // The finds by _id above miss a string 24-hex one an older release stored (ReadAroundAsync), so the copy found
        // by its identifier would be published after the crawl or the recheck served the _id copy, ended or not.
        var copies = new IdentifierCopies();
        copies.Read(recent?.Records ?? []);
        copies.Read(found);
        copies.Read(reposts);
        foreach (var document in unreadable)
            copies.Serve(UpstreamText.Of(document, "_id"));
        ended = [.. ended.Where(t => !copies.Shadows(t) && recent?.Copies?.Shadows(t) != true)];

        ended.ForEach(StampSource);
        var changes = ended.Where(t => FollowsChangesAlone(due.Where(span => Names(t, span.LegacyId)))).ToList();
        var ends = ended.Except(changes).ToList();
        if (ends.Count > 0 && !await PublishByRouteAsync(ends, config, cancellationToken))
            return new PagedCrawlOutcome(0, false);

        var changed = await PublishRecentAsync(changes, config, cancellationToken);
        var published = changed with { Count = ends.Count + changed.Count };
        if (!published.Success)
            return published;

        if (!pending.SequenceEqual(retry))
            await SetVendorStateAsync(PendingTrioStartsKey, retry.Count > 0 ? retry.ToArray() : null, cancellationToken);

        if (gone.Count > 0)
        {
            var deleted = await publisher.Treatments.DeleteTreatmentsAsync(ConnectorSource, gone, cancellationToken);
            _logger.LogInformation(
                "[{ConnectorSource}] Deleted {Records} records of {Treatments} open overrides and temporary targets the source deleted",
                ConnectorSource, deleted, gone.Count);
        }

        foreach (var span in due.Where(span => gone.Contains(span.LegacyId) || Found(span)))
            waiting.Remove(span.LegacyId);
        if (!waited.ToHashSet().SetEquals(waiting.Values))
        {
            _logger.LogInformation(
                "[{ConnectorSource}] {Missing} open overrides and temporary targets are missing from the source and wait to be found gone {Times} times",
                ConnectorSource, waiting.Count, TimesGone);
            await SetVendorStateAsync(MissingSpansKey, waiting.Count > 0 ? waiting.Values.ToArray() : null, cancellationToken);
        }

        foreach (var span in due.Where(span => !gone.Contains(span.LegacyId) && (Found(span) || !failed.Contains(span.LegacyId))))
        {
            var running = live.Any(t => Names(t, span.LegacyId) && !SentDuration.Ends(t));
            if (Found(span))
                _lookups.Remember(LookupSource, FoundOpen(span.LegacyId), now + 2 * LookUpAgainAfter);
            if (!RecheckTrio(span) || waiting.ContainsKey(span.LegacyId))
                _lookups.Remember(LookupSource, span.LegacyId,
                    now + (running && span.Running && now - span.At < RecentlyStarted ? RunningLookUpAgainAfter : LookUpAgainAfter));
        }

        await SetVendorStateAsync<StoredTreatmentKey>(
            OpenSpanRecheckKey, last, cancellationToken);
        return published;
    }

    /// <summary>
    ///     Whether a document for <paramref name="spans"/> is published only where the source changed it: each has an end,
    ///     and a fingerprint to tell a change by. A Trio one without a fingerprint is taken as it stands, since a
    ///     planned end is no sign that the source ended it.
    /// </summary>
    private static bool FollowsChangesAlone(IEnumerable<StoredTreatmentKey> spans)
    {
        var named = spans.ToList();
        return named.Count > 0 && named.TrueForAll(span => span.End is not null && (span.Fingerprinted || span.Trio));
    }

    /// <summary>
    ///     Runs a lookup of one span. One that fails, or runs out of time (<see cref="FindTimeLimit"/>), adds
    ///     <paramref name="id"/> to <paramref name="failed"/> and holds back no other: the span is asked for again after
    ///     <see cref="FullReconcileEvery"/>, behind the others. After <see cref="FewMissing"/> failures, or with
    ///     <see cref="_spanFinds"/> used up, none is sent, and the span has its turn in the next sync.
    /// </summary>
    private async Task TryLookUpSpanAsync(
        string id, HashSet<string> failed, Func<CancellationToken, Task> lookUpAsync, CancellationToken cancellationToken)
    {
        if (failed.Contains(id))
            return;

        if (failed.Count >= FewMissing || _spanFinds.Left <= TimeSpan.Zero)
        {
            failed.Add(id);
            return;
        }

        try
        {
            await FindWithinAsync(_spanFinds, async limited =>
            {
                await lookUpAsync(limited);
                return true;
            }, cancellationToken);
        }
        catch (Exception ex) when (ConnectorFaults.IsSourceFailure(ex, cancellationToken))
        {
            _logger.LogWarning(ex,
                "[{ConnectorSource}] Looking an override or temporary target up failed; asking again in a later sync", ConnectorSource);
            LookupFailed(id, failed);
        }
    }

    /// <summary>The time the lookups of single spans have in one sync, open and closed ones together.</summary>
    private FindAllowance _spanFinds = new();

    private void LookupFailed(string id, HashSet<string> failed)
    {
        failed.Add(id);
        var now = Clock.GetUtcNow().UtcDateTime;
        _lookups.Remember(LookupSource, id, now + FullReconcileEvery);
        _lookups.Remember(LookupSource, LookupFailed(id), now + LookUpAgainAfter);
    }

    /// <summary>What a span found at its last lookup is remembered as, so that it can vouch for the lookup of one that comes due alone.</summary>
    private static string FoundOpen(string id) => "found open:" + id;

    private static string LookupFailed(string id) => "lookup failed:" + id;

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
    ///     ObjectId on every release. When the first read fails, it throws.
    /// </summary>
    /// <param name="open">The spans to read again.</param>
    /// <param name="take">Takes what each read served.</param>
    /// <param name="found">Whether what was taken so far answers a span.</param>
    /// <param name="failed">Takes the spans whose own find failed (<see cref="TryLookUpSpanAsync"/>).</param>
    /// <param name="cancellationToken">Cancels the reads.</param>
    private async Task ReadOpenSpansAsync(
        IReadOnlyList<StoredTreatmentKey> open, Action<Served<Treatment>> take, Func<StoredTreatmentKey, bool> found,
        HashSet<string> failed, CancellationToken cancellationToken)
    {
        var url = $"/api/v1/treatments.json?count={Math.Max(_currentConfig.MaxCount, open.Count)}"
                  + string.Concat(open.SelectMany(span => LegacyIdCase.UpstreamForms(span.LegacyId))
                      .Select((form, i) => $"&find[_id][$in][{i}]={Uri.EscapeDataString(form)}"));
        take(await FetchDocumentsAsync<Treatment>(url, "FetchOpenSpans", cancellationToken));

        foreach (var span in open.Where(span => MongoObjectId.IsObjectIdAnyCase(span.LegacyId) && !found(span)))
            await TryLookUpSpanAsync(
                span.LegacyId, failed,
                async limited => take(await FindTreatmentByObjectIdAsync(span.LegacyId, limited)), cancellationToken);
    }

    /// <summary>
    ///     The documents with a <c>created_at</c> within <see cref="ReconcileReadMargin"/> of
    ///     <paramref name="at"/> that name <paramref name="legacyId"/>, by <c>_id</c> in either case,
    ///     <c>id</c> or <c>identifier</c>. A miss is confirmed this way because 15.0.7 and 15.0.8 cast a
    ///     24-hex value of <see cref="ReadOpenSpansAsync"/>, so they do not find a document an older release stored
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
