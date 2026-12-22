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
    ///     <see cref="FindTreatmentsAtAnyDateAsync"/>, where a treatment this source stores under its own <c>_id</c> as
    ///     well does not hold the row it names by a hash. The crawl stores a treatment so when it moved further than the
    ///     store resolves a hash, and the row left at the old time would show its doses twice. One with an unread dose
    ///     holds the row, which can be the only copy of that dose.
    /// </summary>
    private async Task FindMovedTreatmentsAsync(
        Func<DateTime, DateTime, CancellationToken, Task<IReadOnlyDictionary<string, DateTime>>> storedAsync,
        IReadOnlyCollection<string> ids, List<Treatment> found, ISet<string> held, CancellationToken cancellationToken)
    {
        await FindTreatmentsAtAnyDateAsync(ids, found, held, cancellationToken);

        foreach (var id in ids)
        {
            var holding = found.Where(t => Names(t, id)).ToList();
            var storedTwice = holding.Count > 0
                && holding.All(t => NamesByHash(t, id) && t.UnreadDoses == UnreadDoses.None);
            foreach (var treatment in holding)
                storedTwice = storedTwice && await IsStoredUnderOwnIdAsync(storedAsync, treatment, cancellationToken);

            if (storedTwice)
                held.Remove(id);
        }
    }

    /// <summary>Whether this source stores <paramref name="treatment"/> at its time under the <c>_id</c> it was served with.</summary>
    private static async Task<bool> IsStoredUnderOwnIdAsync(
        Func<DateTime, DateTime, CancellationToken, Task<IReadOnlyDictionary<string, DateTime>>> storedAsync,
        Treatment treatment, CancellationToken cancellationToken) =>
        treatment.Id is { Length: > 0 } id
        && TreatmentTime(treatment) is { } at
        && (await storedAsync(at - ReconcileReadMargin, at + ReconcileReadMargin, cancellationToken))
            .ContainsKey(LegacyIdCase.Stored(id)!);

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
    ///     read is left out, since the publish would date it now, and so is one that names its row by a hash and is
    ///     stored under its own <c>_id</c> as well.
    /// </summary>
    /// <param name="gone">The delete pass, with what its lookups served (<see cref="GoneUpstream.Found"/>).</param>
    /// <param name="ids">The ids looked up and held.</param>
    /// <param name="served">The copies of the window's read.</param>
    /// <param name="cancellationToken">Cancels the reads of the store.</param>
    private async Task<List<Treatment>> FoundUpstreamAsync(
        GoneUpstream gone, IReadOnlyCollection<string> ids, IdentifierCopies? served, CancellationToken cancellationToken)
    {
        var named = gone.Found
            .Where(t => t.Id is { Length: > 0 } && ids.Any(id => Names(t, id)))
            .DistinctBy(t => LegacyIdCase.Stored(t.Id))
            .ToList();
        var copies = new IdentifierCopies();
        copies.Read(named);
        named.RemoveAll(t => TreatmentTime(t) is null || copies.Shadows(t) || served?.Shadows(t) == true);

        var publish = new List<Treatment>();
        foreach (var treatment in named)
        {
            if (ids.Any(id => NamesByHash(treatment, id)) && await IsStoredUnderOwnIdAsync(gone.StoredAsync, treatment, cancellationToken))
                continue;

            treatment.DataSource = ConnectorSource;
            publish.Add(treatment);
        }

        return publish;
    }

    /// <summary>
    ///     Gives each of <paramref name="found"/> that names its row by a hash the id of that row. The store resolves a
    ///     hash only among the rows timed near the document, so it would store one that moved further a second time.
    /// </summary>
    private static void PointAtHashedRows(IReadOnlyList<Treatment> found, IReadOnlyCollection<string> ids)
    {
        foreach (var treatment in found)
        {
            if (ids.FirstOrDefault(id => NamesByHash(treatment, id)) is { } stored)
                treatment.Id = stored;
        }
    }
}
