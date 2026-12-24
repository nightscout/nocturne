using Microsoft.Extensions.Logging;
using Nocturne.Connectors.Core.Utilities;
using Nocturne.Core.Models;

namespace Nocturne.Connectors.Nightscout.Services;

public partial class NightscoutConnectorServiceBase<TConfig>
{
    /// <summary>
    ///     The most values a find lists. Nightscout's query parser (<c>qs</c>, <c>arrayLimit</c>) keeps 20 values as a
    ///     list on every release and makes an object of a longer one, which <c>[$in]</c> refuses.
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
    ///     deleted. A failure ends the search and keeps what was found before it. One that ran out of time also stops
    ///     the search of this collection for <see cref="FullReconcileEvery"/>.
    /// </remarks>
    /// <param name="gone">The delete pass, whose <see cref="GoneUpstream.Found"/> takes the documents found.</param>
    /// <param name="missing">Each id the read did not return, with its stored time.</param>
    /// <param name="held">Takes the ids a document found names.</param>
    /// <param name="cancellationToken">Cancels the finds.</param>
    private async Task FindMovedAsync(
        GoneUpstream gone, IReadOnlyCollection<(string Id, DateTime At)> missing, ISet<string> held, CancellationToken cancellationToken)
    {
        var now = Clock.GetUtcNow().UtcDateTime;
        if (_movedFinds.Left <= TimeSpan.Zero || LookedUpRecently(MovesCutOff(gone.Collection), now))
            return;

        try
        {
            await FindWithinAsync(_movedFinds, async limited =>
            {
                foreach (var asked in Due(AskedInList).Chunk(ValuesPerList).Take(ListsPerSync))
                {
                    string[] objectIds = [.. asked.Where(MongoObjectId.IsObjectIdAnyCase)];
                    if (objectIds.Length > 0)
                        await FindAsync(objectIds, FindIn("_id", objectIds), limited);

                    string[] left = [.. asked.Where(id => !held.Contains(id))];
                    if (left.Length > 0)
                        await FindAsync(left, FindStringIds(left.SelectMany(LegacyIdCase.UpstreamForms)), limited);

                    NotFound(asked, AskedInList);
                }

                return true;
            }, cancellationToken);

            string[] alone =
            [
                .. Due(AskedAlone)
                    .Where(id => MongoObjectId.IsObjectIdAnyCase(id) && !held.Contains(id) && LookedUpRecently(AskedInList(id), now))
                    .Take(SingleFindsPerSync),
            ];
            if (alone.Length > 0 && _movedFinds.Left > TimeSpan.Zero)
            {
                await FindWithinAsync(_movedFinds, async limited =>
                {
                    foreach (var id in alone)
                    {
                        await FindAsync([id], FindAny("_id", [id]), limited);
                        NotFound([id], AskedAlone);
                    }

                    return true;
                }, cancellationToken);
            }
        }
        catch (Exception ex) when (ConnectorFaults.IsSourceFailure(ex, cancellationToken))
        {
            if (ex is FindsCutOffException)
                _lookups.Remember(LookupSource, MovesCutOff(gone.Collection), now + FullReconcileEvery);
            _logger.LogWarning(ex,
                "[{ConnectorSource}] Looking for moved {Collection} by id failed; looking for the rest in a later sync",
                ConnectorSource, gone.Collection);
        }

        _logger.LogInformation(
            "[{ConnectorSource}] Found {Found} of {Missing} missing {Collection} at the source by id",
            ConnectorSource, held.Count, missing.Count, gone.Collection);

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
            foreach (var document in await gone.FindOnceAsync(path, limited))
            {
                string[] named = [.. asked.Where(id => Names(document, id))];
                if (named.Length == 0)
                    continue;

                gone.Found.Add(document);
                held.UnionWith(named);
            }
        }

        void NotFound(string[] asked, Func<string, string> askedAs)
        {
            foreach (var id in asked.Where(id => !held.Contains(id)))
            {
                _lookups.Remember(LookupSource, askedAs(id), now + LookUpAgainAfter);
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
