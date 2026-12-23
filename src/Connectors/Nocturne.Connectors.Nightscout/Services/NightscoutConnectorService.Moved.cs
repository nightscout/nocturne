using Microsoft.Extensions.Logging;
using Nocturne.Core.Models;

namespace Nocturne.Connectors.Nightscout.Services;

public partial class NightscoutConnectorServiceBase<TConfig>
{
    /// <summary>
    ///     The most ids one find names. Each is sent in up to four forms, so a find lists at most 20 values. How long a
    ///     list Nightscout's query parser accepts is not checked here.
    /// </summary>
    private const int IdsPerFind = 5;

    /// <summary>
    ///     The time the searches of every date of this sync have, for all its collections. The finds of
    ///     <see cref="FindMovedRecordAsync"/> have their own: one of those not sent decides that a record is gone.
    /// </summary>
    private FindAllowance _movedFinds = new();

    /// <summary>
    ///     Searches every date for <paramref name="ids"/>, which <see cref="TreatmentExistsUpstreamAsync"/> did not find:
    ///     by a string <c>_id</c>, by <c>id</c>, then by <c>identifier</c>. That lookup has asked for an ObjectId at any
    ///     date already. The source may read its whole collection for each of the last two fields, so
    ///     ids share a find: a sync sends at most three for every <see cref="IdsPerFind"/> treatments it would
    ///     otherwise delete, and none when it would delete none.
    /// </summary>
    private Task FindTreatmentsAtAnyDateAsync(
        IReadOnlyCollection<string> ids, List<ProcessableDocumentBase> found, ISet<string> held, CancellationToken cancellationToken)
    {
        return FindAtAnyDateAsync<Treatment>(ids, found, held,
            cancellationToken,
            (asked, ct) => FindByStringIdAsync<Treatment>("treatments", asked, ct, maxAttempts: 1),
            (asked, ct) => FindAsync(FindAny("id", [.. asked.SelectMany(LegacyIdCase.UpstreamForms)]), ct),
            (asked, ct) => FindAsync(FindIdentifiers(asked), ct));

        // Nightscout searches only the last four days unless the find bounds created_at.
        Task<Served<Treatment>> FindAsync(string find, CancellationToken ct) => FetchDocumentsAsync<Treatment>(
            BuildCreatedAtUrl("treatments", DateTime.UnixEpoch, null) + find, LookUpMoved<Treatment>(), ct, maxAttempts: 1);
    }

    /// <summary>
    ///     As <see cref="FindTreatmentsAtAnyDateAsync"/>, for entries <see cref="EntryExistsUpstreamAsync"/> did not
    ///     find: by a string <c>_id</c>, then by <c>identifier</c>, which that lookup asks for near the stored time only.
    ///     The second find bounds <c>date</c> for the reason given there, so it does not reach an entry whose
    ///     <c>date</c> is not a number.
    /// </summary>
    private Task FindEntriesAtAnyDateAsync(
        IReadOnlyCollection<string> ids, List<ProcessableDocumentBase> found, ISet<string> held, CancellationToken cancellationToken) =>
        FindAtAnyDateAsync<Entry>(ids, found, held,
            cancellationToken,
            (asked, ct) => FindByStringIdAsync<Entry>("entries", asked, ct, maxAttempts: 1),
            (asked, ct) => FetchDocumentsAsync<Entry>(
                BuildEntriesUrl(DateTime.UnixEpoch, null, _currentConfig.MaxCount) + FindIdentifiers(asked),
                LookUpMoved<Entry>(), ct, maxAttempts: 1));

    /// <summary>
    ///     As <see cref="FindTreatmentsAtAnyDateAsync"/>, for activities by a string <c>_id</c> alone:
    ///     <see cref="ActivityExistsUpstreamAsync"/> has asked for the other keys at any date.
    /// </summary>
    private Task FindActivitiesAtAnyDateAsync(
        IReadOnlyCollection<string> ids, List<ProcessableDocumentBase> found, ISet<string> held, CancellationToken cancellationToken) =>
        FindAtAnyDateAsync<Activity>(ids, found, held,
            cancellationToken,
            (asked, ct) => FindByStringIdAsync<Activity>("activity", asked, ct, maxAttempts: 1));

    /// <summary>
    ///     Sends each of <paramref name="finds"/> for the ids no earlier one found, <see cref="IdsPerFind"/> at a time.
    ///     The finds of a group are tried once and end together (<see cref="FindWithinAsync{T}"/>). When they are cut
    ///     off, the ids not found are not looked up again before <see cref="LookUpAgainAfter"/>, so a source
    ///     that is slow to answer is not asked by every sync.
    /// </summary>
    /// <remarks>
    ///     An id is asked for only while its row is in the window of a full reconcile. A source that is too slow each
    ///     time until then keeps a row whose document it no longer has.
    /// </remarks>
    /// <param name="ids">The ids the source is about to be taken to have lost.</param>
    /// <param name="found">Takes every document served.</param>
    /// <param name="held">Takes the ids that are not shown to be gone (<see cref="Take{T}"/>).</param>
    /// <param name="cancellationToken">Cancels the finds.</param>
    /// <param name="finds">The finds, each given the ids it asks for and the token it sends with.</param>
    /// <exception cref="TimeoutException">The finds were cut off, or an earlier collection's used all the time.</exception>
    private async Task FindAtAnyDateAsync<T>(
        IReadOnlyCollection<string> ids, List<ProcessableDocumentBase> found, ISet<string> held,
        CancellationToken cancellationToken, params Func<string[], CancellationToken, Task<Served<T>>>[] finds)
        where T : ProcessableDocumentBase
    {
        try
        {
            foreach (var group in ids.Chunk(IdsPerFind))
            {
                await FindMovedWithinAsync(async limited =>
                {
                    foreach (var find in finds)
                    {
                        string[] asked = [.. group.Where(id => !held.Contains(id))];
                        if (asked.Length > 0)
                            Take(await find(asked, limited), asked, found, held);
                    }

                    return true;
                }, cancellationToken);
            }
        }
        catch (FindsCutOffException)
        {
            RememberCutOff(ids.Where(id => !held.Contains(id)).Select(CutOff));
            throw;
        }
    }

    private static string LookUpMoved<T>() => $"LookUpMoved{typeof(T).Name}";

    /// <summary>
    ///     The documents of <paramref name="collection"/> stored under one of <paramref name="ids"/> as a string <c>_id</c>, at whatever time.
    ///     <c>[$in]</c> matches a string on every release, except a 24-hex one on 15.0.7 and 15.0.8, which cast it.
    /// </summary>
    private Task<Served<T>> FindByStringIdAsync<T>(
        string collection, string[] ids, CancellationToken cancellationToken, int? maxAttempts = null)
        where T : ProcessableDocumentBase =>
        FetchDocumentsAsync<T>(
            $"/api/v1/{collection}.json?count={_currentConfig.MaxCount}"
            + FindIn("_id", ids.SelectMany(LegacyIdCase.UpstreamForms)),
            LookUpMoved<T>(), cancellationToken, maxAttempts: maxAttempts);

    /// <summary>The most values one <c>[$in]</c> lists, as many as <see cref="IdsPerFind"/> allows a find.</summary>
    private const int ValuesPerFind = 20;

    /// <summary>
    ///     The <see cref="ValuesPerFind"/> of <paramref name="served"/> nearest in time to each of
    ///     <paramref name="times"/>: a source changes the form it stores an <c>_id</c> in when it is upgraded or the
    ///     uploader changes, so the documents beside a missing one are the most like it.
    /// </summary>
    private static string[] Nearest(IReadOnlyDictionary<string, DateTime> served, IEnumerable<DateTime> times) =>
    [
        .. times.Distinct()
            .SelectMany(at => served.OrderBy(s => (s.Value - at).Duration()).Take(ValuesPerFind).Select(s => s.Key))
            .Distinct(StringComparer.Ordinal),
    ];

    /// <summary>
    ///     Whether the source cannot find by <c>_id</c> one of <paramref name="served"/>, documents it has just served
    ///     under a 24-hex one. 15.0.7 and 15.0.8 cast such a value to an ObjectId in every find, so they do not find a
    ///     document that has it as a string, though they serve it, and nothing they answer shows such a document gone.
    /// </summary>
    /// <remarks>
    ///     Up to 15.0.6 an <c>[$in]</c> finds the strings and a plain find the ObjectIds; on 15.0.7 and 15.0.8 both find
    ///     the ObjectIds; from 15.0.9 both find either. So the ids an <c>[$in]</c> leaves out are all of one form, and a
    ///     plain find of one of them decides. A missing string <c>_id</c> with only ObjectIds among
    ///     <paramref name="served"/> is not told from a deleted ObjectId.
    /// </remarks>
    /// <param name="collection">The collection.</param>
    /// <param name="cutOffKeys">What is remembered for a while when the finds are cut off, of the ids about to be taken as gone.</param>
    /// <param name="served">The ids to compare (<see cref="Nearest"/>).</param>
    /// <param name="cancellationToken">Cancels the finds.</param>
    /// <exception cref="TimeoutException">The finds were cut off, or an earlier search used all the time.</exception>
    private async Task<bool> HidesAnyOfAsync<T>(
        string collection, IReadOnlyCollection<string> cutOffKeys, string[] served, CancellationToken cancellationToken)
        where T : ProcessableDocumentBase
    {
        if (served.Length == 0)
            return false;

        try
        {
            return await FindMovedWithinAsync(async limited =>
            {
                foreach (var ids in served.Chunk(ValuesPerFind))
                {
                    var found = await FindAsync(ValuesPerFind, FindIn("_id", ids), limited);
                    if (ids.FirstOrDefault(id => !Holds(found, id)) is { } left)
                        return !Holds(await FindAsync(1, FindAny("_id", [left]), limited), left);
                }

                return false;
            }, cancellationToken);
        }
        catch (FindsCutOffException)
        {
            RememberCutOff(cutOffKeys);
            throw;
        }

        Task<Served<T>> FindAsync(int count, string find, CancellationToken ct) => FetchDocumentsAsync<T>(
            $"/api/v1/{collection}.json?count={count}{find}", "CompareIds", ct, maxAttempts: 1);

        static bool Holds(Served<T> answer, string id) =>
            answer.Documents.Any(d => string.Equals(d.Id, id, StringComparison.OrdinalIgnoreCase))
            || answer.Unreadable.Any(d => MayBe(d, id));
    }

    /// <summary>Runs <paramref name="finds"/> in the time <see cref="_movedFinds"/> has left (<see cref="FindWithinAsync{T}"/>).</summary>
    /// <exception cref="TimeoutException">The finds were cut off, or there was no time left.</exception>
    private Task<T> FindMovedWithinAsync<T>(Func<CancellationToken, Task<T>> finds, CancellationToken cancellationToken) =>
        _movedFinds.Left <= TimeSpan.Zero
            ? throw new TimeoutException("Finds by id used all the time they have in a sync.")
            : FindWithinAsync(_movedFinds, finds, cancellationToken);

    private void RememberCutOff(IEnumerable<string> keys)
    {
        var until = Clock.GetUtcNow().UtcDateTime + LookUpAgainAfter;
        foreach (var key in keys)
            _lookups.Remember(LookupSource, key, until);
    }

    /// <summary>
    ///     Takes what a find for <paramref name="asked"/> served. An id a document names, or an unreadable one may, is
    ///     held. A document that names none of them comes from a source that ignored the find, and a full page can have
    ///     left one out, so either proves nothing and holds every id asked for.
    /// </summary>
    private void Take<T>(Served<T> served, string[] asked, List<ProcessableDocumentBase> found, ISet<string> held)
        where T : ProcessableDocumentBase
    {
        found.AddRange(served.Documents);
        var provesNothing = served.Count >= _currentConfig.MaxCount
            || served.Documents.Any(d => !asked.Any(id => NamesInAnyCase(d, id)))
            || served.Unreadable.Any(d => !asked.Any(id => MayBe(d, id)));
        held.UnionWith(asked.Where(id => provesNothing
            || served.Documents.Any(d => NamesInAnyCase(d, id))
            || served.Unreadable.Any(d => MayBe(d, id))));
    }

    /// <summary>
    ///     The documents the lookups of <paramref name="gone"/> served that are stored under one of <paramref name="ids"/>, for the
    ///     recent publish: the source holds each, but not where the window's read would have served it. Published, a
    ///     moved one takes its rows to its new time. One that did not change is not written. One with no time that can be
    ///     read is left out, since the publish would date it now.
    /// </summary>
    /// <param name="gone">The delete pass, with what its lookups served (<see cref="GoneUpstream.Found"/>).</param>
    /// <param name="ids">The ids looked up and held.</param>
    /// <param name="recent">The window's read, with its copies.</param>
    private List<T> FoundUpstream<T>(GoneUpstream gone, IReadOnlyCollection<string> ids, RecentRecords<T> recent)
        where T : ProcessableDocumentBase
    {
        var named = gone.Found.OfType<T>()
            .Where(d => d.Id is { Length: > 0 } && ids.Any(id => Names(d, id)))
            .DistinctBy(d => LegacyIdCase.Stored(d.Id))
            .ToList();
        var copies = new IdentifierCopies();
        copies.Read(named);
        named.RemoveAll(d => recent.TimeOf(d) is null || copies.Shadows(d) || recent.Copies?.Shadows(d) == true);

        foreach (var document in named)
            StampSource(document);
        return named;
    }

    /// <summary>Names this connector as the source of a document a lookup served, as the crawl does for one it reads.</summary>
    private void StampSource(ProcessableDocumentBase document)
    {
        switch (document)
        {
            case Entry entry:
                entry.DataSource = ConnectorSource;
                break;
            case Treatment treatment:
                treatment.DataSource = ConnectorSource;
                break;
            case Activity activity:
                activity.DataSource = ConnectorSource;
                break;
        }
    }

    /// <summary>A document published under the <paramref name="Key"/> of the row it names by a hash.</summary>
    /// <param name="Key">The id of the row.</param>
    /// <param name="OwnId">The document's own <c>_id</c>, as a row would be stored under it.</param>
    /// <param name="At">The document's time.</param>
    private readonly record struct HashedRow(string Key, string OwnId, DateTime At);

    /// <summary>
    ///     Gives each of <paramref name="found"/> that names its row by a hash the id of that row. The store resolves a
    ///     hash only among the rows timed near the document, so it would store one that moved further a second time.
    /// </summary>
    /// <returns>
    ///     The documents given another id whose copies can go (<see cref="DeleteCopiesOfHashedRowsAsync"/>). One with a
    ///     <c>syncIdentifier</c> is not among them: the store finds a row by it whatever id the row has, so the row
    ///     under the <c>_id</c> can be the only one of its part.
    /// </returns>
    private static List<HashedRow> PointAtHashedRows(IReadOnlyList<Treatment> found, IReadOnlyCollection<string> ids)
    {
        var pointed = new List<HashedRow>();
        foreach (var treatment in found)
        {
            if (ids.FirstOrDefault(id => NamesByHash(treatment, id)) is not { } key || TreatmentTime(treatment) is not { } at)
                continue;

            if (string.IsNullOrEmpty(treatment.SyncIdentifier))
                pointed.Add(new HashedRow(key, LegacyIdCase.Stored(treatment.Id)!, at));
            treatment.Id = key;
        }

        return pointed;
    }

    /// <summary>
    ///     Deletes what the crawl stored under a document's own <c>_id</c> before the document was published under the
    ///     key of its row. The row under the key stays, since that is what the store resolves the hash to from then on,
    ///     from a deleted row as well. The publish does not say what it wrote, so a copy goes only while the store holds
    ///     a row under the key at the time of the copy.
    /// </summary>
    /// <remarks>
    ///     A copy is looked for within <see cref="ReconcileReadMargin"/> of the document's <c>created_at</c>. One the
    ///     store dated by another field, further away than that, is not found and stays. So do a second temp basal or
    ///     bolus calculation of a document with a <c>syncIdentifier</c>, which the store does not find by it.
    /// </remarks>
    private async Task DeleteCopiesOfHashedRowsAsync(
        GoneUpstream gone, IReadOnlyList<HashedRow> pointed, CancellationToken cancellationToken)
    {
        var copies = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (key, ownId, at) in pointed)
        {
            var around = await gone.StoredAsync(at - ReconcileReadMargin, at + ReconcileReadMargin, cancellationToken);
            if (around.TryGetValue(ownId, out var copyAt)
                && (copyAt - at).Duration() <= ReconcileReadMargin
                && (await gone.StoredAsync(copyAt, copyAt, cancellationToken)).TryGetValue(key, out var keyAt)
                && keyAt == copyAt)
                copies.Add(ownId);
        }

        if (copies.Count == 0)
            return;

        var deleted = await gone.DeleteAsync(copies, cancellationToken);
        _logger.LogInformation(
            "[{ConnectorSource}] Deleted {Records} records of {Copies} {Collection} that were stored a second time",
            ConnectorSource, deleted, copies.Count, gone.Collection);
    }
}
