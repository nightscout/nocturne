using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models;
using Nocturne.Core.Models.V4;

namespace Nocturne.API.Services.Profiles.Resolvers;

/// <summary>
/// The stores the profile store holds at each time, and which of them is the default then, as
/// Nightscout reads them off the profile document in force (<c>profileFromTime</c>,
/// <c>activeProfileToTime</c> in lib/profilefunctions.js): a document's stores replace the previous
/// document's, and a profile switch naming a store the document does not hold reads its default.
/// Before the first document, the newest one is in force, as Nightscout's <c>profileFromTime</c>
/// falls back to <c>data[0]</c>.
/// </summary>
/// <remarks>
/// The newest document, and the one holding the tenant's <see cref="TherapySettings.IsDefault"/>
/// row, default to that row's store: a user who picks another default changes the newest document's,
/// as Nightscout's in-place PUT of the document does. The newest document an app uploaded keeps reading it
/// once rows written on their own through the V4 API follow, if it came after the IsDefault row: until such a
/// row was written it was the newest, and a row that only adds its store does not change the time before it.
/// Any other document defaults to its recorded
/// <see cref="TherapySettings.DocumentDefaultProfile"/> when it holds that store. A row decomposed
/// before that was recorded defaults to the first of these it holds, since a document usually keeps
/// the <c>defaultProfile</c> of the one before it: the IsDefault row's store; the store the document
/// before it defaulted to; a store named <c>Default</c>, which is what a Nightscout document without
/// a <c>defaultProfile</c> reads; else its newest store.
/// A row written on its own through the V4 API adds its store to the document in force and, unless it
/// is that row or the newest, leaves the default as it was.
/// </remarks>
internal sealed class ProfileStoreTimeline
{
    /// <summary>The store read when there is no profile document at all.</summary>
    internal const string ImplicitDefault = "Default";

    private static readonly IReadOnlyDictionary<string, string> NoSources = new Dictionary<string, string>();

    private readonly Epoch[] _epochs;
    private readonly Dictionary<string, int> _positions;
    private readonly Dictionary<string, List<string>> _joiners;
    private readonly Dictionary<string, List<string>> _heirs;

    private ProfileStoreTimeline(
        Epoch[] epochs,
        Dictionary<string, int> positions,
        Dictionary<string, List<string>> joiners,
        Dictionary<string, List<string>> heirs,
        IReadOnlySet<string> names)
    {
        Names = names;
        _epochs = epochs;
        _positions = positions;
        _joiners = joiners;
        _heirs = heirs;
        HasRowsWrittenThroughV4 = epochs.Any(e => e.Sources is not null);
    }

    /// <summary>The time from <paramref name="StartMills"/> on, until the next epoch starts.</summary>
    /// <param name="StartMills">The Unix millisecond the epoch takes over.</param>
    /// <param name="Stores">
    /// The stores served from <paramref name="StartMills"/> on, <paramref name="Default"/> among them; for a
    /// row written on its own through the V4 API, also each store served before it (see <paramref name="Sources"/>).
    /// </param>
    /// <param name="Default">The store read when none is named.</param>
    /// <param name="DocumentId">The document that takes over at <paramref name="StartMills"/>.</param>
    /// <param name="Sources">
    /// For a row written on its own through the V4 API, each store it serves without holding it and
    /// the document that store is read from; <c>null</c> for a document, which carries all of its stores.
    /// </param>
    /// <param name="Chosen">Whether <paramref name="Default"/> is the tenant's chosen default rather than one read off the documents.</param>
    /// <param name="DiffersAsNewest">
    /// For a row written on its own through the V4 API, whether it reads a default a legacy document
    /// before it recorded, other than the <see cref="TherapySettings.IsDefault"/> row's store it would
    /// read as the newest, and with it other stores. Not read for a document.
    /// </param>
    /// <param name="FollowsChoice">
    /// Whether <paramref name="Default"/> moves once another profile is chosen: it is the choice, and not also what
    /// the document would default to without it.
    /// </param>
    private sealed record Epoch(
        long StartMills, IReadOnlySet<string> Stores, string Default, string DocumentId,
        IReadOnlyDictionary<string, string>? Sources, bool Chosen, bool DiffersAsNewest, bool FollowsChoice);

    public static ProfileStoreTimeline From(IReadOnlyList<ProfileStoreRow> rows)
    {
        var documents = rows
            .GroupBy(r => r.DocumentId, StringComparer.Ordinal)
            .Select(g => (Start: g.Max(r => r.Timestamp), Id: g.Key, Rows: g.ToList()))
            .OrderBy(d => d.Start)
            .ThenBy(d => d.Id, StringComparer.Ordinal)
            .ToList();

        var chosenRow = rows.Where(r => r.IsDefault).MaxBy(r => r.Timestamp);
        var chosen = chosenRow?.ProfileName;

        var epochs = new Epoch[documents.Count];
        var positions = new Dictionary<string, int>(documents.Count, StringComparer.Ordinal);
        var joiners = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        var lastUploaded = documents.FindLastIndex(d => d.Rows.Any(r => r.FromDocument));
        var flagged = documents.FindIndex(d => d.Id == chosenRow?.DocumentId);
        // The documents whose default is read off each document's, or off the one holding the IsDefault row.
        var heirs = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        // The newest document so far, in this order, holding each store.
        var holders = new Dictionary<string, string>(StringComparer.Ordinal);
        var stores = new HashSet<string>(StringComparer.Ordinal);
        string? previous = null;
        string? unchosen = null;
        var afterLegacy = false;
        for (var i = 0; i < documents.Count; i++)
        {
            var document = documents[i];
            var names = document.Rows.Select(r => r.ProfileName).ToHashSet(StringComparer.Ordinal);
            var fromDocument = document.Rows.Any(r => r.FromDocument);

            // Epochs share one set while no store is added, so a tenant's edits do not each hold its names.
            if (fromDocument)
                stores = names;
            else if (!names.IsSubsetOf(stores))
                stores = new HashSet<string>(stores.Concat(names), StringComparer.Ordinal);

            var recorded = fromDocument
                ? document.Rows.Select(r => r.DocumentDefault).FirstOrDefault(d => d is not null && names.Contains(d))
                : null;
            unchosen = i >= lastUploaded ? null
                : fromDocument ? recorded
                : unchosen;
            var takesChosen = chosen is not null
                && (i == documents.Count - 1 || document.Rows.Any(r => r.IsDefault) || (i > flagged && i >= lastUploaded));
            var defaultStore = takesChosen
                ? chosen!
                : recorded
                    ?? (fromDocument || previous is null
                        ? DocumentDefault(document.Rows, names, previous, chosen)
                        : previous);

            // What the default was read off, beside the document's own rows: the IsDefault row's
            // document, the document before this one, or, for a document without a recorded default,
            // both, as DocumentDefault reads them.
            if (takesChosen)
                Inherit(heirs, chosenRow!.DocumentId, document.Id);
            else if (recorded is null)
            {
                if (chosenRow is not null && (fromDocument || previous is null))
                    Inherit(heirs, chosenRow.DocumentId, document.Id);
                if (i > 0)
                    Inherit(heirs, documents[i - 1].Id, document.Id);
            }

            // Without a legacy document before it, a row reading another default than the IsDefault
            // row's comes before that row, so it was the newest only before that row was written, and
            // that write re-sends it as a document reading its default off the row's.
            afterLegacy |= fromDocument;

            if (!stores.Contains(defaultStore))
                stores = new HashSet<string>(stores.Append(defaultStore), StringComparer.Ordinal);

            Dictionary<string, string>? sources = null;
            if (!fromDocument)
            {
                sources = new Dictionary<string, string>(StringComparer.Ordinal);
                foreach (var store in stores)
                {
                    if (names.Contains(store))
                        continue;
                    var source = holders.GetValueOrDefault(store);
                    if (source is null)
                        continue;
                    sources[store] = source;
                    if (!joiners.TryGetValue(source, out var joining))
                        joiners[source] = joining = [];
                    joining.Add(document.Id);
                }
            }

            foreach (var name in names)
                holders[name] = document.Id;

            var differsAsNewest = afterLegacy && chosen is not null
                && !string.Equals(defaultStore, chosen, StringComparison.Ordinal);
            epochs[i] = new Epoch(
                document.Start.ToMills(), stores, defaultStore, document.Id, sources, takesChosen, differsAsNewest,
                !string.Equals(defaultStore, unchosen, StringComparison.Ordinal));
            positions[document.Id] = i;
            previous = defaultStore;
        }

        return new ProfileStoreTimeline(
            epochs, positions, joiners, heirs, holders.Keys.ToHashSet(StringComparer.Ordinal));
    }

    private static void Inherit(Dictionary<string, List<string>> heirs, string from, string heir)
    {
        if (string.Equals(from, heir, StringComparison.Ordinal))
            return;
        if (!heirs.TryGetValue(from, out var list))
            heirs[from] = list = [];
        list.Add(heir);
    }

    private static string DocumentDefault(
        List<ProfileStoreRow> rows, HashSet<string> names, string? previous, string? chosen)
    {
        if (chosen is not null && names.Contains(chosen))
            return chosen;
        if (previous is not null && names.Contains(previous))
            return previous;
        if (names.Contains(ImplicitDefault))
            return ImplicitDefault;
        return rows
            .OrderByDescending(r => r.Timestamp)
            .ThenBy(r => r.ProfileName, StringComparer.Ordinal)
            .First()
            .ProfileName;
    }

    /// <summary>
    /// The store the document <paramref name="documentId"/> defaults to while it is in force, or
    /// <c>null</c> when no row of the timeline belongs to it.
    /// </summary>
    public string? DocumentDefaultOf(string documentId) =>
        _positions.TryGetValue(documentId, out var i) ? _epochs[i].Default : null;

    /// <summary>
    /// Whether the default of the document <paramref name="documentId"/> is the tenant's chosen default
    /// (its <see cref="TherapySettings.IsDefault"/> row) and not one read off the documents.
    /// </summary>
    public bool DocumentDefaultIsChosen(string documentId) =>
        _positions.TryGetValue(documentId, out var i) && _epochs[i].Chosen;

    /// <summary>Whether a row of the timeline belongs to the document <paramref name="documentId"/>.</summary>
    public bool Contains(string documentId) => _positions.ContainsKey(documentId);

    /// <summary>
    /// Whether a row of the timeline was written on its own through the V4 API: without one, no
    /// document joins a store (<see cref="JoinedStoresOf"/>) and none has dependents.
    /// </summary>
    public bool HasRowsWrittenThroughV4 { get; }

    /// <summary>
    /// For a row written on its own through the V4 API, the stores the profile store holds while it
    /// is in force besides its own, each with the document it is read from: the newest at or before
    /// it, in this timeline's order, that holds the store. Empty for a document decomposed from a
    /// legacy profile document, which carries all of its stores, and for one not in the timeline.
    /// </summary>
    public IReadOnlyDictionary<string, string> JoinedStoresOf(string documentId) =>
        _positions.TryGetValue(documentId, out var i) ? _epochs[i].Sources ?? NoSources : NoSources;

    /// <summary>
    /// The rows written on their own through the V4 API that join a store from the document
    /// <paramref name="documentId"/> (<see cref="JoinedStoresOf"/>): those a write to one of its
    /// stores' schedules changes.
    /// </summary>
    public IEnumerable<string> JoinersOf(string documentId) =>
        _joiners.TryGetValue(documentId, out var joining) ? joining : [];

    /// <summary>
    /// The rows written on their own through the V4 API whose served stores or default a write to a
    /// row of the document <paramref name="documentId"/> can change without writing them: those that
    /// join a store from it (<see cref="JoinersOf"/>); for a legacy document, every one after it up to
    /// the next document, whose stores it replaces, and every one before it back to the document before, which kept
    /// the chosen default until it came; for a row, the one before it, which may have been the newest
    /// until it came, when it is the newest or that one reads another default as an older document
    /// than as the newest; and every one whose default is read off its, through any number of
    /// documents: the one after it that keeps its default, or, for the document holding the
    /// <see cref="TherapySettings.IsDefault"/> row, the newest, so a move or delete of that flag
    /// reaches every document whose default it changes.
    /// </summary>
    /// <remarks>
    /// The one before is taken for every written document, not only the newest, because an upload of
    /// several rows after the newest pushes the document that was the newest several places back, and
    /// a history page may hold only the first of those rows. An older document reads another default
    /// than as the newest only when a legacy document before it recorded one other than the IsDefault
    /// row's store, so in a tenant writing only through V4 the one before is taken for the newest alone.
    /// </remarks>
    public IEnumerable<string> DependentsOf(string documentId) =>
        _positions.TryGetValue(documentId, out var i) ? DependentsAt(i).Distinct(StringComparer.Ordinal) : [];

    private IEnumerable<string> DependentsAt(int i)
    {
        var documentId = _epochs[i].DocumentId;

        if (_joiners.TryGetValue(documentId, out var joining))
        {
            foreach (var joiner in joining)
                yield return joiner;
        }

        if (_epochs[i].Sources is null)
        {
            for (var next = i + 1; next < _epochs.Length && _epochs[next].Sources is not null; next++)
                yield return _epochs[next].DocumentId;
        }

        if (_epochs[i].Sources is null)
        {
            for (var before = i - 1; before >= 0 && _epochs[before].Sources is not null; before--)
                yield return _epochs[before].DocumentId;
        }
        else if (i > 0 && _epochs[i - 1].Sources is not null
            && (i == _epochs.Length - 1 || _epochs[i - 1].DiffersAsNewest))
        {
            yield return _epochs[i - 1].DocumentId;
        }

        var seen = new HashSet<string>(StringComparer.Ordinal) { documentId };
        var pending = new Queue<string>([documentId]);
        while (pending.TryDequeue(out var from))
        {
            if (!_heirs.TryGetValue(from, out var heirs))
                continue;
            foreach (var heir in heirs)
            {
                if (!seen.Add(heir))
                    continue;
                pending.Enqueue(heir);
                if (_epochs[_positions[heir]].Sources is not null)
                    yield return heir;
            }
        }
    }

    /// <summary>The store read at <paramref name="timeMills"/> when no profile switch names one.</summary>
    public string DefaultAt(long timeMills) => EpochAt(timeMills)?.Default ?? ImplicitDefault;

    /// <summary>Every store a stored row holds, at any time.</summary>
    public IReadOnlySet<string> Names { get; }

    /// <summary>The default of a document that starts later.</summary>
    /// <param name="Store">The store it defaults to.</param>
    /// <param name="StartMills">When it takes over.</param>
    /// <param name="EndMills">When the next document takes over; null for the newest.</param>
    /// <param name="FollowsChoice">Whether choosing another default profile moves it.</param>
    public readonly record struct LaterDefault(string Store, long StartMills, long? EndMills, bool FollowsChoice);

    /// <summary>The default of each document that starts after <paramref name="timeMills"/> and is in force for some time, in order.</summary>
    public IEnumerable<LaterDefault> DefaultsAfter(long timeMills)
    {
        for (var i = 0; i < _epochs.Length; i++)
        {
            var epoch = _epochs[i];
            var end = i + 1 < _epochs.Length ? _epochs[i + 1].StartMills : (long?)null;
            if (epoch.StartMills > timeMills && end != epoch.StartMills)
                yield return new LaterDefault(epoch.Default, epoch.StartMills, end, epoch.FollowsChoice);
        }
    }

    /// <summary>
    /// Whether a document uploaded by <paramref name="timeMills"/> holds <paramref name="store"/>: before
    /// the first, none does, so a profile switch from then reads the schedules it was uploaded with,
    /// the only ones from its own time.
    /// </summary>
    public bool Holds(string store, long timeMills) =>
        EpochAt(timeMills, newestBeforeFirst: false)?.Stores.Contains(store) == true;

    /// <summary>
    /// The store read at <paramref name="timeMills"/> for a profile switch naming
    /// <paramref name="requested"/>, or for none when it is null: the store it names when the document
    /// in force holds it, else that document's default. With no document at all, the store it names.
    /// </summary>
    public string StoreFor(string? requested, long timeMills)
    {
        if (requested is null)
            return DefaultAt(timeMills);
        return EpochAt(timeMills) is { } epoch && !epoch.Stores.Contains(requested)
            ? epoch.Default
            : requested;
    }

    /// <summary>The times inside (<paramref name="fromMills"/>, <paramref name="toMills"/>) a document takes over, in order.</summary>
    public IEnumerable<long> ChangesWithin(long fromMills, long toMills) =>
        _epochs.Select(e => e.StartMills).Where(s => s > fromMills && s < toMills).Distinct();

    private Epoch? EpochAt(long timeMills, bool newestBeforeFirst = true)
    {
        int low = 0, high = _epochs.Length - 1, found = -1;
        while (low <= high)
        {
            var mid = low + (high - low) / 2;
            if (_epochs[mid].StartMills <= timeMills)
            {
                found = mid;
                low = mid + 1;
            }
            else
            {
                high = mid - 1;
            }
        }

        if (found >= 0)
            return _epochs[found];
        return newestBeforeFirst && _epochs.Length > 0 ? _epochs[^1] : null;
    }
}

/// <summary>The tenant's <see cref="ProfileStoreTimeline"/>, read once per scope.</summary>
/// <remarks>Not cached across requests: no cache family is cleared when a profile write changes it.</remarks>
internal sealed class ProfileStoreTimelineSource
{
    private readonly ITherapySettingsRepository _therapySettings;
    private ProfileStoreTimeline? _timeline;

    public ProfileStoreTimelineSource(ITherapySettingsRepository therapySettings)
    {
        _therapySettings = therapySettings;
    }

    public async Task<ProfileStoreTimeline> GetAsync(CancellationToken ct) =>
        _timeline ??= ProfileStoreTimeline.From(await _therapySettings.GetStoreIndexAsync(ct));
}
