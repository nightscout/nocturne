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
    ///     As <see cref="SingleFindsPerSync"/>, for a full reconcile. The oldest rows of its window are in no other, so
    ///     what it does not ask for waits an hour. Past the first <see cref="SingleFindsPerSync"/> it ends early rather
    ///     than be cut off, at half the time it has.
    /// </summary>
    private const int SingleFindsPerFullReconcile = 60;

    /// <summary>The most groups of <see cref="IdsPerFind"/> ids one sync asks for by <see cref="GoneUpstream.ClientKeyFinds"/>.</summary>
    private const int ClientKeyGroupsPerSync = 2;

    /// <summary>
    ///     Looks for the documents of <paramref name="missing"/>, too many to be taken as deleted, at whatever time: a
    ///     corrected clock moves hours of records at once. It asks by <c>_id</c> first, which is indexed: in lists for
    ///     the ObjectIds, by a pattern for those a list did not serve and for every other id
    ///     (<see cref="FindStringIds"/>), then one by one for the ObjectIds still not found, since a list matches an
    ///     ObjectId only from 15.0.7 on. The few of the ids no find by <c>_id</c> served are then asked for by
    ///     <see cref="GoneUpstream.ClientKeyFinds"/>, which can read the whole collection. An id never asked for goes before one that was, so records the source lost do
    ///     not keep moved ones waiting until they leave the window. Of each, the oldest go first, as they leave it first.
    /// </summary>
    /// <remarks>
    ///     An id not found proves nothing here. It is not asked for again before <see cref="LookUpAgainAfter"/>, so the
    ///     next sync goes on with the others, but it is remembered under keys of its own and still counts as missing:
    ///     otherwise each search would bring a source that lost its data closer to the limit under which rows are
    ///     deleted. The ones found do leave the count, so a later sync can look the few that are left up and delete
    ///     those it confirms gone. A failure ends the lists or the finds one by one, keeps what was found before it, and
    ///     puts the ids asked for off for <see cref="FullReconcileEvery"/>, so that a find the source always refuses
    ///     does not block the ids behind it. One that ran out of time also stops the search of this collection that long,
    ///     or, by <see cref="GoneUpstream.ClientKeyFinds"/>, those finds alone for <see cref="LookUpAgainAfter"/>.
    /// </remarks>
    /// <param name="gone">The delete pass, whose <see cref="GoneUpstream.Found"/> takes the documents found.</param>
    /// <param name="missing">Each id the read did not return, with its stored time.</param>
    /// <param name="held">Takes the ids a document found names.</param>
    /// <param name="full">Whether this is the full reconcile (<see cref="RecentRecords{T}.Full"/>).</param>
    /// <param name="cancellationToken">Cancels the finds.</param>
    private async Task FindMovedAsync(
        GoneUpstream gone, IReadOnlyCollection<(string Id, DateTime At)> missing, ISet<string> held, bool full,
        CancellationToken cancellationToken)
    {
        var now = Clock.GetUtcNow().UtcDateTime;
        if (LookedUpRecently(MovesCutOff(gone.Collection), now))
            return;

        var lists = Due(AskedInList).Chunk(ValuesPerList).Take(ListsPerSync).ToList();
        await SearchAsync(lists, AskedInList, MovesCutOff(gone.Collection), FullReconcileEvery, async (asked, limited) =>
        {
            string[] objectIds = [.. asked.Where(MongoObjectId.IsObjectIdAnyCase)];
            if (objectIds.Length > 0)
                await FindByIdAsync(objectIds, FindIn("_id", objectIds), limited);

            string[] left = [.. asked.Where(id => !held.Contains(id))];
            if (left.Length > 0)
                await FindByIdAsync(left, FindStringIds(left.SelectMany(LegacyIdCase.UpstreamForms)), limited);
        });
        if (LookedUpRecently(MovesCutOff(gone.Collection), now))
            return;

        var alone = Due(AskedAlone)
            .Where(id => MongoObjectId.IsObjectIdAnyCase(id) && LookedUpRecently(AskedInList(id), now))
            .Take(full ? SingleFindsPerFullReconcile : SingleFindsPerSync).Chunk(1).ToList();
        await SearchAsync(
            alone, AskedAlone, MovesCutOff(gone.Collection), FullReconcileEvery,
            (asked, limited) => FindByIdAsync(asked, FindAny("_id", asked), limited), SingleFindsPerSync);

        var byClientKey = gone.ClientKeyFinds.Count == 0 || LookedUpRecently(ClientKeysCutOff(gone.Collection), now)
            ? []
            : Due(AskedByClientKey)
                .Where(id => LookedUpRecently(MongoObjectId.IsObjectIdAnyCase(id) ? AskedAlone(id) : AskedInList(id), now))
                .Take(IdsPerFind * ClientKeyGroupsPerSync).Chunk(IdsPerFind).ToList();
        await SearchAsync(byClientKey, AskedByClientKey, ClientKeysCutOff(gone.Collection), LookUpAgainAfter, async (asked, limited) =>
        {
            foreach (var find in gone.ClientKeyFinds)
            {
                string[] left = [.. asked.Where(id => !held.Contains(id))];
                if (left.Length > 0)
                    await FindAsync(
                        left, BuildCreatedAtUrl(gone.Collection, DateTime.UnixEpoch, null, left.Length * CopiesPerId) + find(left), limited);
            }
        });

        if (lists.Count + alone.Count + byClientKey.Count > 0)
            _logger.LogInformation(
                "[{ConnectorSource}] Found {Found} of {Missing} missing {Collection} at the source by id",
                ConnectorSource, held.Count, missing.Count, gone.Collection);

        async Task SearchAsync(
            List<string[]> groups, Func<string, string> askedAs, string cutOff, TimeSpan cutOffFor,
            Func<string[], CancellationToken, Task> findAsync, int whateverTheTime = int.MaxValue)
        {
            if (groups.Count == 0)
                return;

            string[] asking = [];
            var started = Clock.GetTimestamp();
            var time = _movedFinds.Left < FindTimeLimit ? _movedFinds.Left : FindTimeLimit;
            try
            {
                await FindMovedWithinAsync(async limited =>
                {
                    foreach (var (i, group) in groups.Index())
                    {
                        if (i >= whateverTheTime && Clock.GetElapsedTime(started) > time / 2)
                            break;

                        asking = group;
                        await findAsync(group, limited);
                        NotFound(group, askedAs, LookUpAgainAfter);
                    }

                    return true;
                }, cancellationToken);
            }
            catch (Exception ex) when (ConnectorFaults.IsSourceFailure(ex, cancellationToken))
            {
                // With less than the full time, it is the searches before this one that were slow.
                if (ex is not FindsCutOffException || time == FindTimeLimit)
                    NotFound(asking, askedAs, FullReconcileEvery);
                if (ex is FindsCutOffException && time == FindTimeLimit)
                    _lookups.Remember(LookupSource, cutOff, now + cutOffFor);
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

        // A release that matches an ObjectId and its string form alike can serve two documents for one id.
        Task FindByIdAsync(string[] asked, string find, CancellationToken limited) =>
            FindAsync(asked, $"/api/v1/{gone.Collection}.json?count={asked.Length * 2}{find}", limited);

        async Task FindAsync(string[] asked, string path, CancellationToken limited)
        {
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

    private static string AskedByClientKey(string id) => "asked by client key:" + id;

    /// <summary>As <paramref name="asked"/>, for as long as a row can stay in a window.</summary>
    private static string Before(string asked) => "before:" + asked;

    private static string MovesCutOff(string collection) => "moves cut off:" + collection;

    private static string ClientKeysCutOff(string collection) => "client keys cut off:" + collection;
}
