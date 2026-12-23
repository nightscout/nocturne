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
    ///     Searches every date for <paramref name="ids"/>, which <see cref="TreatmentExistsUpstreamAsync"/> did not find:
    ///     by a string <c>_id</c>, by <c>id</c>, then by <c>identifier</c>. That lookup has asked for an ObjectId at any
    ///     date already. The last two fields are not indexed, so the source reads its whole collection for each, and
    ///     ids share a find: a sync sends at most three for every <see cref="IdsPerFind"/> treatments it would
    ///     otherwise delete, and none when it would delete none.
    /// </summary>
    /// <param name="ids">The ids the source is about to be taken to have lost.</param>
    /// <param name="found">Takes every document served.</param>
    /// <param name="held">Takes the ids that are not shown to be gone (<see cref="Take"/>).</param>
    /// <param name="cancellationToken">Cancels the reads.</param>
    private async Task FindTreatmentsAtAnyDateAsync(
        IReadOnlyCollection<string> ids, List<Treatment> found, ISet<string> held, CancellationToken cancellationToken)
    {
        Func<string[], Task<Served<Treatment>>>[] finds =
        [
            asked => FindTreatmentsByStringIdAsync(asked, cancellationToken),
            asked => FindAsync(FindAny("id", [.. asked.SelectMany(LegacyIdCase.UpstreamForms)])),
            asked => FindAsync(FindIdentifiers(asked)),
        ];

        foreach (var group in ids.Chunk(IdsPerFind))
        {
            foreach (var find in finds)
            {
                string[] asked = [.. group.Where(id => !held.Contains(id))];
                if (asked.Length > 0)
                    Take(await find(asked), asked, found, held);
            }
        }

        // Nightscout searches only the last four days unless the find bounds created_at.
        Task<Served<Treatment>> FindAsync(string find) => FetchDocumentsAsync<Treatment>(
            BuildCreatedAtUrl("treatments", DateTime.UnixEpoch, null) + find, "LookUpMovedTreatment", cancellationToken);
    }

    /// <summary>
    ///     The documents stored under one of <paramref name="ids"/> as a string <c>_id</c>, at whatever time.
    ///     <c>[$in]</c> matches a string on every release, except a 24-hex one on 15.0.7 and 15.0.8, which cast it.
    /// </summary>
    private Task<Served<Treatment>> FindTreatmentsByStringIdAsync(string[] ids, CancellationToken cancellationToken) =>
        FetchDocumentsAsync<Treatment>(
            $"/api/v1/treatments.json?count={_currentConfig.MaxCount}"
            + FindIn("_id", ids.SelectMany(LegacyIdCase.UpstreamForms)),
            "LookUpMovedTreatment", cancellationToken);

    /// <summary>
    ///     Takes what a find for <paramref name="asked"/> served. An id a document names, or an unreadable one may, is
    ///     held. A document that names none of them comes from a source that ignored the find, and a full page can have
    ///     left one out, so either proves nothing and holds every id asked for.
    /// </summary>
    private void Take(Served<Treatment> served, string[] asked, List<Treatment> found, ISet<string> held)
    {
        found.AddRange(served.Documents);
        var provesNothing = served.Count >= _currentConfig.MaxCount
            || served.Documents.Any(t => !asked.Any(id => NamesInAnyCase(t, id)))
            || served.Unreadable.Any(d => !asked.Any(id => MayBe(d, id)));
        held.UnionWith(asked.Where(id => provesNothing
            || served.Documents.Any(t => NamesInAnyCase(t, id))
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
    /// <param name="served">The copies of the window's read.</param>
    private List<Treatment> FoundUpstream(GoneUpstream gone, IReadOnlyCollection<string> ids, IdentifierCopies? served)
    {
        var named = gone.Found
            .Where(t => t.Id is { Length: > 0 } && ids.Any(id => Names(t, id)))
            .DistinctBy(t => LegacyIdCase.Stored(t.Id))
            .ToList();
        var copies = new IdentifierCopies();
        copies.Read(named);
        named.RemoveAll(t => TreatmentTime(t) is null || copies.Shadows(t) || served?.Shadows(t) == true);

        foreach (var treatment in named)
            treatment.DataSource = ConnectorSource;
        return named;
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
                && (await gone.StoredAsync(copyAt, copyAt, cancellationToken)).ContainsKey(key))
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
