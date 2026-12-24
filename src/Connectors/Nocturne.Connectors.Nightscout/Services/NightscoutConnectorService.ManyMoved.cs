using Microsoft.Extensions.Logging;
using Nocturne.Connectors.Core.Utilities;
using Nocturne.Core.Models;

namespace Nocturne.Connectors.Nightscout.Services;

public partial class NightscoutConnectorServiceBase<TConfig>
{
    /// <summary>
    ///     The most values a find lists. Up to 15.0.8 Nightscout's query parser (<c>qs</c>, <c>arrayLimit</c>) makes an
    ///     object of a longer list, which <c>[$in]</c> refuses: the find fails and can end the server's process. Checked
    ///     on the images of 15.0.6 and 15.0.8.
    /// </summary>
    private const int ValuesPerList = 20;

    /// <summary>The most lists of ids one sync asks one collection for (<see cref="FindMovedAsync"/>).</summary>
    private const int ListsPerSync = 5;

    /// <summary>The most ids one sync asks one collection for one by one (<see cref="FindMovedAsync"/>).</summary>
    private const int SingleFindsPerSync = 10;

    /// <summary>
    ///     Looks for the documents of <paramref name="missing"/>, too many to be taken as deleted, at whatever time: a
    ///     corrected clock moves hours of records at once. It asks by <c>_id</c> alone, which is indexed: in lists for
    ///     the ObjectIds, by a pattern for those a list did not serve and for every other id
    ///     (<see cref="FindStringIds"/>), then one by one for the ObjectIds still not found, since a list matches an
    ///     ObjectId only from 15.0.7 on. An id never asked for goes before one that was, so records the source lost do
    ///     not keep moved ones waiting until they leave the window. Of each, the oldest go first, as they leave it first.
    /// </summary>
    /// <remarks>
    ///     An id not found proves nothing here. It is not asked for again before <see cref="LookUpAgainAfter"/>, so the
    ///     next sync goes on with the others, but it is remembered under keys of its own and still counts as missing:
    ///     otherwise each search would bring a source that lost its data closer to the limit under which rows are
    ///     deleted. The ones found do leave the count, so a later sync can look the few that are left up and delete
    ///     those it confirms gone. A failure ends the lists or the finds one by one, keeps what was found before it, and
    ///     puts the ids asked for off for <see cref="FullReconcileEvery"/>, so that a find the source always refuses
    ///     does not block the ids behind it. One that ran out of time also stops the search of this collection that long.
    /// </remarks>
    /// <param name="gone">The delete pass, whose <see cref="GoneUpstream.Found"/> takes the documents found.</param>
    /// <param name="missing">Each id the read did not return, with its stored time.</param>
    /// <param name="held">Takes the ids a document found names.</param>
    /// <param name="cancellationToken">Cancels the finds.</param>
    private async Task FindMovedAsync(
        GoneUpstream gone, IReadOnlyCollection<(string Id, DateTime At)> missing, ISet<string> held, CancellationToken cancellationToken)
    {
        var now = Clock.GetUtcNow().UtcDateTime;
        if (LookedUpRecently(MovesCutOff(gone.Collection), now))
            return;

        var lists = Due(AskedInList).Chunk(ValuesPerList).Take(ListsPerSync).ToList();
        await SearchAsync(lists, AskedInList, async (asked, limited) =>
        {
            string[] objectIds = [.. asked.Where(MongoObjectId.IsObjectIdAnyCase)];
            if (objectIds.Length > 0)
                await FindAsync(objectIds, FindIn("_id", objectIds), limited);

            string[] left = [.. asked.Where(id => !held.Contains(id))];
            if (left.Length > 0)
                await FindAsync(left, FindStringIds(left.SelectMany(LegacyIdCase.UpstreamForms)), limited);
        });
        if (LookedUpRecently(MovesCutOff(gone.Collection), now))
            return;

        var alone = Due(AskedAlone)
            .Where(id => MongoObjectId.IsObjectIdAnyCase(id) && LookedUpRecently(AskedInList(id), now))
            .Take(SingleFindsPerSync).Chunk(1).ToList();
        await SearchAsync(alone, AskedAlone, (asked, limited) => FindAsync(asked, FindAny("_id", asked), limited));

        if (lists.Count + alone.Count > 0)
            _logger.LogInformation(
                "[{ConnectorSource}] Found {Found} of {Missing} missing {Collection} at the source by id",
                ConnectorSource, held.Count, missing.Count, gone.Collection);

        async Task SearchAsync(
            List<string[]> groups, Func<string, string> askedAs, Func<string[], CancellationToken, Task> findAsync)
        {
            if (groups.Count == 0)
                return;

            string[] asking = [];
            try
            {
                await FindMovedWithinAsync(async limited =>
                {
                    foreach (var group in groups)
                    {
                        asking = group;
                        await findAsync(group, limited);
                        NotFound(group, askedAs, LookUpAgainAfter);
                    }

                    return true;
                }, cancellationToken);
            }
            catch (Exception ex) when (ConnectorFaults.IsSourceFailure(ex, cancellationToken))
            {
                NotFound(asking, askedAs, FullReconcileEvery);
                if (ex is FindsCutOffException)
                    _lookups.Remember(LookupSource, MovesCutOff(gone.Collection), now + FullReconcileEvery);
                _logger.LogWarning(ex,
                    "[{ConnectorSource}] Looking for moved {Collection} by id failed; looking for the rest in a later sync",
                    ConnectorSource, gone.Collection);
            }
        }

        string[] Due(Func<string, string> askedAs) =>
        [
            .. missing.Where(m => !LookedUpRecently(askedAs(m.Id), now))
                .OrderBy(m => LookedUpRecently(Before(askedAs(m.Id)), now))
                .ThenBy(m => m.At).ThenBy(m => m.Id, StringComparer.Ordinal)
                .Select(m => m.Id),
        ];

        async Task FindAsync(string[] asked, string find, CancellationToken limited)
        {
            // A release that matches an ObjectId and its string form alike can serve two documents for one id.
            var path = $"/api/v1/{gone.Collection}.json?count={asked.Length * 2}{find}";
            var documents = await gone.FindOnceAsync(path, limited);
            gone.Found.AddRange(documents);
            held.UnionWith(asked.Where(id => documents.Any(document => Names(document, id))));
        }

        void NotFound(string[] asked, Func<string, string> askedAs, TimeSpan again)
        {
            foreach (var id in asked.Where(id => !held.Contains(id)))
            {
                _lookups.Remember(LookupSource, askedAs(id), now + again);
                _lookups.Remember(LookupSource, Before(askedAs(id)), now + WideningLimit);
            }
        }
    }

    private static string AskedInList(string id) => "asked in a list:" + id;

    private static string AskedAlone(string id) => "asked alone:" + id;

    /// <summary>As <paramref name="asked"/>, for as long as a row can stay in a window.</summary>
    private static string Before(string asked) => "before:" + asked;

    private static string MovesCutOff(string collection) => "moves cut off:" + collection;
}
