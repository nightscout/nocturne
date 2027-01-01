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
public sealed record MealBolus(string LegacyId, bool NamesCarbs, bool Deleted, bool GivesWay = false, bool TakesOver = false)
{
    /// <summary>
    ///     The legacy id of the bolus that this one is a copy of, for a source that holds the carbs of one bolus several times.
    ///     What a person changed or deleted under one of them counts for each.
    /// </summary>
    public string? CopyOf { get; init; }

    /// <summary>What a bolus and its copies share.</summary>
    internal string Event => CopyOf ?? LegacyId;
}

/// <summary>A carb entry of the source, also one it has deleted or that this publish does not write.</summary>
/// <param name="LegacyId">The legacy id of the entry.</param>
/// <param name="Carbs">Its carbs in grams.</param>
/// <param name="Deleted">Whether the source has deleted the entry, and this sync deletes its record.</param>
/// <param name="Boluses">The boluses that can hold its carbs, the most likely first.</param>
public sealed record MealEntry(string LegacyId, double Carbs, bool Deleted, IReadOnlyList<MealBolus> Boluses)
{
    /// <summary>
    ///     The legacy id of the entry that this one is a copy of, for a source that holds one entry several times. The carbs
    ///     of an entry and its copies are in the meal once, and one that is stored or that a person deleted stands for them all.
    ///     It can be a bolus of <see cref="Boluses"/>: the entry then holds the carbs that the bolus names, under an id that
    ///     the source no longer has.
    /// </summary>
    public string? CopyOf { get; init; }

    /// <summary>
    ///     Whether a person deleted the carbs of the bolus while this entry was stored beside them. The entry is what they kept,
    ///     also when it is not stored now.
    /// </summary>
    public bool Kept { get; init; }

    /// <summary>What an entry and its copies share.</summary>
    internal string Event => CopyOf ?? LegacyId;
}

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

        var outcomes = entries.ToDictionary(entry => entry.LegacyId, OutcomeOf);

        SettleEarlierReleases();
        foreach (var bolus in entries.SelectMany(entry => entry.Boluses).Where(bolus => bolus.NamesCarbs).Distinct())
            SettleNamed(bolus, [.. entries.Where(entry => entry.Boluses.Contains(bolus))]);

        foreach (var id in successors.Keys.ToList())
            while (successors.TryGetValue(successors[id], out var next))
                successors[id] = next;

        return new MealCarbs([.. records.Where(record => !leftOut.Contains(record.LegacyId!))], delete) { Successors = successors };

        // The carbs under a bolus that names none are an entry's only when the amount says so. Others were added to it.
        // The first entry that fits can be the only one another record fits, so records move on to let each have one.
        void SettleEarlierReleases()
        {
            var earlier = new List<Earlier>();
            foreach (var bolus in entries.SelectMany(entry => entry.Boluses).Where(bolus => !bolus.NamesCarbs).Distinct())
            {
                var isLive = live.TryGetValue(bolus.LegacyId, out var held);
                if (isLive ? !bolus.Deleted : deletedByPerson.TryGetValue(bolus.LegacyId, out held))
                    earlier.Add(new Earlier(bolus, held, isLive));
            }

            var recordOf = new Dictionary<string, Earlier>(StringComparer.Ordinal);
            // Entries to cover come first: a record that goes because its entry is gone takes the foods linked to it along.
            foreach (var last in (Settled[])[Settled.Covered, Settled.Gone])
            {
                foreach (var record in earlier.Except(recordOf.Values).ToList())
                    TryAssign(record, last, new HashSet<string>(StringComparer.Ordinal));
            }

            foreach (var (entryId, (bolus, held, isLive)) in recordOf)
            {
                var givesWay = bolus.GivesWay && isLive && !held.Edited && records.Any(record => record.LegacyId == entryId);
                if (outcomes[entryId] is not Settled.Covered || givesWay)
                {
                    delete.Add(bolus.LegacyId);
                    if (outcomes[entryId] is not Settled.Gone)
                        successors[bolus.LegacyId] = entryId;
                    continue;
                }

                leftOut.Add(entryId);
                places[entryId] = new Place(isLive ? (bolus.LegacyId, held.Edited) : null, !isLive);
            }

            bool TryAssign(Earlier record, Settled last, HashSet<string> tried)
            {
                var fitting = entries
                    .Where(entry => outcomes[entry.LegacyId] <= last && Fits(record, entry))
                    .OrderBy(entry => outcomes[entry.LegacyId])
                    .ThenBy(entry => entry.Boluses.TakeWhile(other => other != record.Bolus).Count())
                    .Select(entry => entry.LegacyId)
                    .ToList();
                var given = fitting.Find(id => !recordOf.ContainsKey(id))
                    ?? fitting.Find(id => tried.Add(id) && TryAssign(recordOf[id], last, tried));
                if (given is null)
                    return false;

                recordOf[given] = record;
                return true;
            }

            bool Fits(Earlier record, MealEntry entry) =>
                entry.Boluses.Contains(record.Bolus)
                && (record.Held.Edited || record.Held.Carbs is null || record.Held.Carbs == entry.Carbs)
                && (outcomes[entry.LegacyId] is Settled.Covered || record is { IsLive: true, Held.Edited: false });
        }

        Settled? OutcomeOf(MealEntry entry) => places[entry.LegacyId] switch
        {
            { Row.Edited: false } => Settled.StoredTwice,
            { Row: null, DeletedByPerson: false } when !entry.Deleted => Settled.Covered,
            _ when entry.Deleted && !deletedBefore.Contains(entry.LegacyId) => Settled.Gone,
            _ => null,
        };

        void SettleNamed(MealBolus bolus, List<MealEntry> beside)
        {
            var present = beside.Where(entry => !entry.Deleted).ToList();
            var rows = present.Select(entry => places[entry.LegacyId].Row).OfType<(string LegacyId, bool Edited)>().ToList();
            var unstored = present.Where(entry => places[entry.LegacyId].Row is null).ToList();
            var copies = beside.SelectMany(entry => entry.Boluses).Where(copy => copy.Event == bolus.Event)
                .Select(copy => copy.LegacyId).ToHashSet(StringComparer.Ordinal);
            if (copies.Overlaps(deletedByPerson.Keys) && !live.ContainsKey(bolus.LegacyId))
            {
                if (!deletedByPerson.ContainsKey(bolus.LegacyId))
                    leftOut.Add(bolus.LegacyId);
                // A copy of what is stored goes beside it. It is what is left when the source drops the stored one.
                var stored = present.Where(entry => places[entry.LegacyId].Row is { Edited: false })
                    .Select(entry => entry.Event).ToHashSet(StringComparer.Ordinal);
                leftOut.UnionWith(unstored.Where(entry => !entry.Kept && !stored.Contains(entry.Event)).Select(entry => entry.LegacyId));
                return;
            }

            if (bolus.Deleted)
                return;

            var isEdited = copies.Any(copy => live.TryGetValue(copy, out var held) && held.Edited);
            if (isEdited && !live.ContainsKey(bolus.LegacyId))
            {
                leftOut.UnionWith(unstored.Select(entry => entry.LegacyId).Append(bolus.LegacyId));
                return;
            }

            if (live.ContainsKey(bolus.LegacyId))
            {
                LeaveOutUnstored();
                if (!isEdited && !rows.Any(row => row.Edited))
                    Replace();
                return;
            }

            var named = records.FirstOrDefault(record => record.LegacyId == bolus.LegacyId);
            var earlier = present.Where(entry => entry.Boluses.Any(other => other.LegacyId == entry.CopyOf))
                .Select(entry => places[entry.LegacyId].Row).OfType<(string LegacyId, bool Edited)>().ToList();
            if (earlier.Count > 0)
            {
                LeaveOutUnstored();
                if (earlier.Exists(row => row.Edited))
                    leftOut.Add(bolus.LegacyId);
                else if (named is not null && !rows.Any(row => row.Edited))
                    Replace();
                return;
            }

            if (named is null)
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
                var settled = beside.Where(entry => places[entry.LegacyId] is { DeletedByPerson: true } or { Row: not null })
                    .Select(entry => entry.Event).ToHashSet(StringComparer.Ordinal);
                leftOut.UnionWith(unstored
                    .Where(entry => settled.Contains(entry.Event) && !places[entry.LegacyId].DeletedByPerson)
                    .Select(entry => entry.LegacyId));
                return;
            }

            LeaveOutUnstored();
            Replace();

            void LeaveOutUnstored()
            {
                foreach (var id in unstored.Select(entry => entry.LegacyId))
                {
                    leftOut.Add(id);
                    successors.TryAdd(id, bolus.LegacyId);
                }
            }

            // The copies of a bolus can name amounts that differ a little.
            bool IsNamed(IEnumerable<MealEntry> counted)
            {
                var sum = counted.DistinctBy(entry => entry.Event).Sum(entry => entry.Carbs);
                return records.Any(record => copies.Contains(record.LegacyId!) && Math.Abs(sum - record.Carbs) < 0.01);
            }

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

    /// <summary>What a record of an earlier release does for the entry it is given to, the most wanted first.</summary>
    private enum Settled
    {
        /// <summary>It stands for the entry, which is not written.</summary>
        Covered,

        /// <summary>It is deleted: the entry is stored under its own id too.</summary>
        StoredTwice,

        /// <summary>It is deleted: the source has deleted the entry.</summary>
        Gone,
    }

    /// <summary>Carbs that an earlier release stored under a bolus.</summary>
    private sealed record Earlier(MealBolus Bolus, HeldCarbs Held, bool IsLive);

    private sealed record Place((string LegacyId, bool Edited)? Row, bool DeletedByPerson);
}
