using Nocturne.Core.Models;

namespace Nocturne.Connectors.Nightscout.Services;

public partial class NightscoutConnectorServiceBase<TConfig>
{
    /// <summary>
    ///     The most ids one find names. Each is sent in up to four forms, and Nightscout's query parser stops reading
    ///     an indexed list as a list past its first twenty or so values.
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
    ///     The documents of <paramref name="found"/> that are stored under one of <paramref name="ids"/>, for the
    ///     recent publish: the source holds each, but not where the window's read would have served it. Published, a
    ///     moved one takes its rows to its new time. One that did not change is not written.
    /// </summary>
    /// <param name="found">What the lookups served (<see cref="GoneUpstream.Found"/>).</param>
    /// <param name="ids">The ids looked up and held.</param>
    /// <param name="served">The copies of the window's read.</param>
    private List<Treatment> FoundUpstream(
        IReadOnlyCollection<Treatment> found, IReadOnlyCollection<string> ids, IdentifierCopies? served)
    {
        var named = found
            .Where(t => t.Id is { Length: > 0 } && ids.Any(id => Names(t, id)))
            .DistinctBy(t => LegacyIdCase.Stored(t.Id))
            .ToList();
        var copies = new IdentifierCopies();
        copies.Read(named);
        named.RemoveAll(t => copies.Shadows(t) || served?.Shadows(t) == true);
        foreach (var treatment in named)
            treatment.DataSource = ConnectorSource;
        return named;
    }
}
