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
    private const int ListFindsPerSync = 5;

    /// <summary>The most ids one sync asks one collection for one by one (<see cref="FindMovedAsync"/>).</summary>
    private const int SingleFindsPerSync = 10;

    /// <summary>
    ///     Looks for the documents of <paramref name="missing"/>, too many to be taken as deleted, at whatever time: a
    ///     corrected clock moves hours of records at once. It asks by <c>_id</c> alone, which is indexed: first in lists,
    ///     then one by one for the ObjectIds no list served, since a list matches an ObjectId only from 15.0.7 on. The
    ///     oldest go first, as they leave the window first.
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
        GoneUpstream gone, IEnumerable<(string Id, DateTime At)> missing, ISet<string> held, CancellationToken cancellationToken)
    {
        var now = Clock.GetUtcNow().UtcDateTime;
        if (_movedFinds.Left <= TimeSpan.Zero || LookedUpRecently(MovesCutOff(gone.Collection), now))
            return;

        string[] due = [.. missing.OrderBy(m => m.At).ThenBy(m => m.Id, StringComparer.Ordinal).Select(m => m.Id)];
        try
        {
            await FindWithinAsync(_movedFinds, async limited =>
            {
                var lists = InLists(due.Where(id => !LookedUpRecently(AskedInList(id), now)));
                foreach (var asked in lists.Take(ListFindsPerSync))
                {
                    string[] values = [.. asked.SelectMany(LegacyIdCase.UpstreamForms)];
                    // 15.0.9 matches an ObjectId and its string form, so one value can serve two documents.
                    await FindAsync(asked, $"?count={values.Length * 2}" + FindIn("_id", values), AskedInList, limited);
                }

                return true;
            }, cancellationToken);

            string[] alone =
            [
                .. due.Where(id => MongoObjectId.IsObjectIdAnyCase(id) && !held.Contains(id)
                        && LookedUpRecently(AskedInList(id), now) && !LookedUpRecently(AskedAlone(id), now))
                    .Take(SingleFindsPerSync),
            ];
            if (alone.Length > 0 && _movedFinds.Left > TimeSpan.Zero)
            {
                await FindWithinAsync(_movedFinds, async limited =>
                {
                    foreach (var id in alone)
                        await FindAsync([id], "?count=1" + FindAny("_id", [id]), AskedAlone, limited);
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
            ConnectorSource, held.Count, due.Length, gone.Collection);

        async Task FindAsync(string[] asked, string query, Func<string, string> askedAs, CancellationToken limited)
        {
            foreach (var document in await gone.FindOnceAsync($"/api/v1/{gone.Collection}.json" + query, limited))
            {
                string[] named = [.. asked.Where(id => Names(document, id))];
                if (named.Length == 0)
                    continue;

                gone.Found.Add(document);
                held.UnionWith(named);
            }

            foreach (var id in asked.Where(id => !held.Contains(id)))
                _lookups.Remember(LookupSource, askedAs(id), now + LookUpAgainAfter);
        }
    }

    /// <summary><paramref name="ids"/> in order, in groups whose spellings fit one list (<see cref="ValuesPerList"/>).</summary>
    private static IEnumerable<string[]> InLists(IEnumerable<string> ids)
    {
        var list = new List<string>();
        var values = 0;
        foreach (var id in ids)
        {
            var forms = LegacyIdCase.UpstreamForms(id).Count;
            if (values + forms > ValuesPerList)
            {
                yield return [.. list];
                list.Clear();
                values = 0;
            }

            list.Add(id);
            values += forms;
        }

        if (list.Count > 0)
            yield return [.. list];
    }

    private static string AskedInList(string id) => "asked in a list:" + id;

    private static string AskedAlone(string id) => "asked alone:" + id;

    private static string MovesCutOff(string collection) => "moves cut off:" + collection;
}
