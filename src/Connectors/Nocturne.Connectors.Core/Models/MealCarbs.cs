using Nocturne.Core.Models.V4;

namespace Nocturne.Connectors.Core.Models;

/// <summary>A bolus beside a carb entry, or another place, whose legacy id can hold the carbs of the entry.</summary>
/// <param name="LegacyId">The legacy id of the bolus, which its own carbs are stored under too.</param>
/// <param name="NamesCarbs">
///     Whether the source gives the bolus carbs, which then stand for all the entries beside it. Any other place
///     holds one entry at most, which an earlier release or a sync that could not read the entry stored there.
/// </param>
/// <param name="Deleted">Whether the source has deleted the bolus, and this sync deletes its records.</param>
/// <param name="GivesWay">
///     Whether the entry takes the place of carbs stored here that no person changed, rather than being left out for them.
/// </param>
/// <param name="TakesOver">
///     Whether carbs that the bolus names take the place of entries of the same sum that are stored already and that no
///     person changed, for a source whose entries cannot be read in every sync that reads the bolus.
/// </param>
public sealed record MealBolus(string LegacyId, bool NamesCarbs, bool Deleted, bool GivesWay = false, bool TakesOver = false);

/// <summary>A carb entry of the source, also one it has deleted or that this publish does not write.</summary>
/// <param name="LegacyId">The legacy id of the entry.</param>
/// <param name="Carbs">Its carbs in grams.</param>
/// <param name="Deleted">Whether the source has deleted the entry, and this sync deletes its record.</param>
/// <param name="Boluses">The boluses that can hold its carbs, the most likely first.</param>
public sealed record MealEntry(string LegacyId, double Carbs, bool Deleted, IReadOnlyList<MealBolus> Boluses);

/// <summary>Carbs stored under a legacy id, or that a person deleted from it.</summary>
/// <param name="Carbs">The grams, or null when they are not known.</param>
/// <param name="Edited">Whether a person changed the record.</param>
public readonly record struct HeldCarbs(double? Carbs, bool Edited);

/// <summary>
///     What to write and to delete so that the carbs of a meal are stored once, for a source that gives them as an entry
///     and on the bolus, and can give the two in two reads.
/// </summary>
/// <remarks>
///     What a person changed stands, and covers the other place too. Otherwise the carbs that a bolus names stand for its
///     entries, whichever was read first. Entries of the same sum stay when they are stored already, since a person can
///     have linked foods to them. Entries of that sum that a person deleted stay deleted in both places. When both places
///     are live and a person changed one, both stay: what they entered took the other into account.
/// </remarks>
/// <param name="Write">The records to write.</param>
/// <param name="Delete">The legacy ids of the carbs to delete once those are written.</param>
public sealed record MealCarbs(IReadOnlyList<CarbIntake> Write, IReadOnlySet<string> Delete)
{
    /// <summary>
    ///     The legacy id that holds the carbs of a record of <see cref="Delete"/> from then on, by the legacy id of that
    ///     record, where one does. The foods linked to the record go to it.
    /// </summary>
    public IReadOnlyDictionary<string, string> Successors { get; private init; } = new Dictionary<string, string>();

    /// <param name="records">The carbs of entries and boluses that may be written.</param>
    /// <param name="entries">Every entry of these meals.</param>
    /// <param name="live">What is stored, by legacy id.</param>
    /// <param name="deletedByPerson">What a person deleted, by legacy id.</param>
    /// <param name="deletedBefore">
    ///     The legacy ids that a deleted record had. An entry among them was stored under its own id, so carbs of its amount
    ///     under a bolus are not its own.
    /// </param>
    public static MealCarbs Settle(
        IReadOnlyList<CarbIntake> records,
        IReadOnlyList<MealEntry> entries,
        IReadOnlyDictionary<string, HeldCarbs> live,
        IReadOnlyDictionary<string, HeldCarbs> deletedByPerson,
        IReadOnlySet<string> deletedBefore)
    {
        var leftOut = new HashSet<string>(StringComparer.Ordinal);
        var delete = new HashSet<string>(StringComparer.Ordinal);
        var successors = new Dictionary<string, string>(StringComparer.Ordinal);
        var places = entries.ToDictionary(entry => entry.LegacyId, entry => new Place(
            !entry.Deleted && live.TryGetValue(entry.LegacyId, out var own) ? (entry.LegacyId, own.Edited) : null,
            deletedByPerson.ContainsKey(entry.LegacyId)));

        SettleEarlierReleases();
        foreach (var bolus in entries.SelectMany(entry => entry.Boluses).Where(bolus => bolus.NamesCarbs).Distinct())
            SettleNamed(bolus, [.. entries.Where(entry => entry.Boluses.Contains(bolus))]);

        foreach (var id in successors.Keys.ToList())
            while (successors.TryGetValue(successors[id], out var next))
                successors[id] = next;

        return new MealCarbs([.. records.Where(record => !leftOut.Contains(record.LegacyId!))], delete) { Successors = successors };

        // The carbs under a bolus that names none are an entry's only when the amount says so. Others were added to it.
        void SettleEarlierReleases()
        {
            var matched = new HashSet<string>(StringComparer.Ordinal);
            foreach (var bolus in entries.SelectMany(entry => entry.Boluses).Where(bolus => !bolus.NamesCarbs).Distinct())
            {
                var isLive = live.TryGetValue(bolus.LegacyId, out var held);
                if (isLive ? bolus.Deleted : !deletedByPerson.TryGetValue(bolus.LegacyId, out held))
                    continue;

                var fitting = entries
                    .Where(entry => !matched.Contains(entry.LegacyId)
                        && entry.Boluses.Contains(bolus)
                        && (held.Edited || held.Carbs is null || held.Carbs == entry.Carbs))
                    .OrderBy(entry => entry.Boluses.TakeWhile(other => other != bolus).Count())
                    .ToList();
                if (fitting.Find(entry => !entry.Deleted && places[entry.LegacyId] is { Row: null, DeletedByPerson: false }) is { } covered)
                {
                    matched.Add(covered.LegacyId);
                    if (bolus.GivesWay && isLive && !held.Edited && records.Any(record => record.LegacyId == covered.LegacyId))
                    {
                        delete.Add(bolus.LegacyId);
                        successors[bolus.LegacyId] = covered.LegacyId;
                        continue;
                    }

                    leftOut.Add(covered.LegacyId);
                    places[covered.LegacyId] = new Place(isLive ? (bolus.LegacyId, held.Edited) : null, !isLive);
                }
                else if (!isLive || held.Edited)
                {
                    // Nothing else can be said to be the same carbs.
                }
                else if (fitting.Find(entry => places[entry.LegacyId].Row is { Edited: false }) is { } twice)
                {
                    matched.Add(twice.LegacyId);
                    delete.Add(bolus.LegacyId);
                    successors[bolus.LegacyId] = twice.LegacyId;
                }
                else if (fitting.Find(entry => entry.Deleted && !deletedBefore.Contains(entry.LegacyId)) is { } gone)
                {
                    matched.Add(gone.LegacyId);
                    delete.Add(bolus.LegacyId);
                }
            }
        }

        void SettleNamed(MealBolus bolus, List<MealEntry> beside)
        {
            var present = beside.Where(entry => !entry.Deleted).ToList();
            var rows = present.Select(entry => places[entry.LegacyId].Row).OfType<(string LegacyId, bool Edited)>().ToList();
            var unstored = present.Where(entry => places[entry.LegacyId].Row is null).Select(entry => entry.LegacyId);
            if (deletedByPerson.ContainsKey(bolus.LegacyId) && !live.ContainsKey(bolus.LegacyId))
            {
                leftOut.UnionWith(unstored);
                return;
            }

            if (bolus.Deleted)
                return;

            if (live.TryGetValue(bolus.LegacyId, out var own))
            {
                LeaveOutUnstored();
                if (!own.Edited && !rows.Any(row => row.Edited))
                    Replace();
                return;
            }

            if (records.FirstOrDefault(record => record.LegacyId == bolus.LegacyId) is not { } named)
                return;

            // Only what is stored, was, or will be: an entry this sync does not write leaves the meal short.
            var counted = beside.Where(entry =>
                places[entry.LegacyId].DeletedByPerson
                || (!entry.Deleted && (places[entry.LegacyId].Row is not null || records.Any(record => record.LegacyId == entry.LegacyId))));
            var deleted = beside.Where(entry => places[entry.LegacyId].DeletedByPerson).ToList();
            if (rows.Any(row => row.Edited)
                || (deleted.Count > 0 && IsNamed(deleted))
                || (!bolus.TakesOver && deleted.Count + rows.Count > 0 && IsNamed(counted)))
            {
                leftOut.Add(bolus.LegacyId);
                return;
            }

            LeaveOutUnstored();
            Replace();

            void LeaveOutUnstored()
            {
                foreach (var id in unstored)
                {
                    leftOut.Add(id);
                    successors.TryAdd(id, bolus.LegacyId);
                }
            }

            bool IsNamed(IEnumerable<MealEntry> sum) => Math.Abs(sum.Sum(entry => entry.Carbs) - named.Carbs) < 0.01;

            void Replace()
            {
                leftOut.UnionWith(present.Select(entry => entry.LegacyId));
                foreach (var row in rows)
                {
                    delete.Add(row.LegacyId);
                    successors.TryAdd(row.LegacyId, bolus.LegacyId);
                }
            }
        }
    }

    private sealed record Place((string LegacyId, bool Edited)? Row, bool DeletedByPerson);
}
