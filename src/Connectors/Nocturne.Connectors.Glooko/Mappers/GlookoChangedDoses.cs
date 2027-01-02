using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models.V4;

namespace Nocturne.Connectors.Glooko.Mappers;

/// <summary>The ids that a dose and its carbs are stored under. A pen dose has no carbs, and its id of them is empty.</summary>
public readonly record struct GlookoDoseIds(string Insulin, string Carbs);

/// <summary>A dose of an answer as the ids of its rows are made from it, whether or not its amount is known.</summary>
/// <param name="RawTime">The time as Glooko sent it, which the ids hold.</param>
/// <param name="At">The corrected time.</param>
/// <param name="Carbs">The carbs of the bolus, which the ids hold.</param>
/// <param name="Automatic">Whether it came in the automatic series.</param>
/// <param name="Ids">The ids of its rows.</param>
/// <param name="UnitsWhileUnknown">The amount in the ids of its carbs from before Glooko sent the delivered amount.</param>
/// <param name="IdsWith">The ids its rows would have with another amount.</param>
/// <param name="DeliveredNothing">Whether Glooko sent 0 as the delivered amount, which a missing amount is not.</param>
/// <param name="Complete">Whether the answer holds every dose that could be the one this is, so a stored one it lacks is gone.</param>
/// <param name="Pen">The insulin of a pen dose, which its ids hold, or null for a dose of a pump.</param>
public sealed record GlookoDose(
    DateTime RawTime, DateTime At, double Carbs, bool Automatic, GlookoDoseIds Ids, double UnitsWhileUnknown,
    Func<double, GlookoDoseIds> IdsWith, bool DeliveredNothing, bool Complete, string? Pen = null);

/// <summary>What the changed amounts of an answer do to the stored rows.</summary>
/// <param name="Boluses">The boluses to write onto their stored rows.</param>
/// <param name="Carbs">The carb intakes to write onto their stored rows.</param>
/// <param name="NotDelivered">The stored boluses of which Glooko now says that nothing was delivered.</param>
public sealed record GlookoDoseChanges(
    List<ChangedRecord<Bolus>> Boluses, List<ChangedRecord<CarbIntake>> Carbs, List<Bolus> NotDelivered);

/// <summary>
/// Finds the stored rows of doses whose amount Glooko changed. The id of a row holds the amount, so a changed
/// dose arrives under a new id and a publish would store it a second time.
/// </summary>
/// <remarks>
/// <para>
/// Glooko names no bolus, so a stored row and a new one are taken for one bolus only when nothing else can explain
/// them: at one time and with one carbs value, or for a pen one insulin, exactly one record of a complete answer is not
/// stored, and exactly one stored row is not in that answer. The id of that row must follow from the record with the amount the row
/// holds. A row at that time whose id does not follow, as after a person changed its amount, could be any of the
/// boluses, so it stops the match for all of them. In every doubtful case both rows stay: a dose shown twice can be
/// seen and deleted, and a dose that disappeared cannot be seen. So a stored bolus is given up for one of 0 only when
/// that is also the one bolus the answer holds at its time, whatever the carbs, and never when a person set its amount.
/// </para>
/// <para>
/// The id of a carbs row holds the amount of its bolus. The row takes the id of the answer also when its bolus row
/// does not change, as when the dose is unknown or boluses are not synced. A later answer that proves nothing is
/// published too, and it finds the row only by that id. Carbs whose id does not follow from the bolus row are found by
/// their time and value (<see cref="GlookoV4TreatmentMapper.IsOfBolus"/>).
/// </para>
/// </remarks>
public static class GlookoChangedDoses
{
    /// <summary>
    /// How far from a bolus its row is looked for. The two hold one raw time, so only the time zone it was read in
    /// can part them.
    /// </summary>
    public static readonly TimeSpan Reach = TimeSpan.FromHours(26);

    /// <summary>
    /// The times to read the stored rows of <paramref name="answer"/> between. They do not overlap, and each holds
    /// the boluses of at most <paramref name="length"/>, so an answer of years is not one read.
    /// </summary>
    public static IEnumerable<(DateTime From, DateTime To)> StoredRanges(IReadOnlyList<GlookoDose> answer, TimeSpan length)
    {
        DateTime? readTo = null;
        foreach (var part in answer.Select(dose => dose.At).GroupBy(at => at.Ticks / length.Ticks).OrderBy(part => part.Key))
        {
            var from = part.Min() - Reach;
            var to = part.Max() + Reach;
            // The store keeps microseconds, and both ends of a read are part of it.
            yield return (readTo is { } last && from <= last ? last.AddMicroseconds(1) : from, to);
            readTo = to;
        }
    }

    /// <summary>The boluses, of a pump and of a pen, and the carbs.</summary>
    /// <param name="answer">The boluses of the answer.</param>
    /// <param name="window">The raw times the answer is complete between. A bolus on its edge is left alone.</param>
    /// <param name="writesBoluses">Whether this run stores boluses. Carbs change either way.</param>
    /// <param name="boluses">The boluses mapped from the answer.</param>
    /// <param name="carbs">The carb intakes mapped from the answer.</param>
    /// <param name="storedBoluses">The live boluses of the source within <see cref="Reach"/> of the answer's.</param>
    /// <param name="storedCarbs">As <paramref name="storedBoluses"/>, for its carb intakes.</param>
    public static GlookoDoseChanges Find(
        IReadOnlyList<GlookoDose> answer, (DateTime From, DateTime To) window, bool writesBoluses,
        IReadOnlyList<Bolus> boluses, IReadOnlyList<CarbIntake> carbs,
        IReadOnlyList<Bolus> storedBoluses, IReadOnlyList<CarbIntake> storedCarbs)
    {
        var changes = new GlookoDoseChanges([], [], []);
        // Of the whole answer: a bolus with no amount can have the id of one of 0.
        var sentAt = answer.CountBy(dose => dose.RawTime).ToDictionary();

        var sentCarbs = answer.Select(dose => dose.Ids.Carbs).ToHashSet(StringComparer.Ordinal);
        var bolusOf = ByDoseId(boluses);
        var carbsOf = ByDoseId(carbs);
        var carbRows = storedCarbs
            .Where(row => KeyOf(row) is not null)
            .GroupBy(row => KeyOf(row)!, StringComparer.Ordinal)
            .ToDictionary(rows => rows.Key, rows => rows.First(), StringComparer.Ordinal);
        var unsentCarbsAt = storedCarbs
            .Where(row => GlookoV4TreatmentMapper.IsOfBolus(row) && !sentCarbs.Contains(row.SyncIdentifier!))
            .ToLookup(row => row.Timestamp);

        foreach (var (doses, group, changed, stored) in Compare(answer, window, storedBoluses, row => row.Insulin, IsExtended))
        {
            if (changed is not null && stored is not null)
            {
                if (stored.Automatic != changed.Automatic)
                    continue;
                if (writesBoluses && bolusOf.TryGetValue(changed.Ids.Insulin, out var bolus))
                    changes.Boluses.Add(new ChangedRecord<Bolus>([KeyOf(stored)!], stored.Insulin, bolus));
                else if (writesBoluses && changed.DeliveredNothing && sentAt[changed.RawTime] == 1
                    && !((IPersonEditable)stored).HoldsEdit(nameof(Bolus.Insulin)))
                    changes.NotDelivered.Add(stored);
            }

            var newCarbs = group
                .Where(dose => !carbRows.ContainsKey(dose.Ids.Carbs) && carbsOf.ContainsKey(dose.Ids.Carbs))
                .Take(2).ToList();
            if (newCarbs.Count != 1)
                continue;

            var meal = newCarbs[0];
            var carbsRow =
                (stored is not null && meal.Ids == changed?.Ids ? UnsentCarbs(meal, stored.Insulin) : null)
                ?? UnsentCarbs(meal, meal.UnitsWhileUnknown)
                ?? OnlyCarbsAt(doses[0].At, meal.Carbs, doses);
            if (carbsRow is not null)
                changes.Carbs.Add(new ChangedRecord<CarbIntake>(
                    [KeyOf(carbsRow)!], carbsRow.Carbs, carbsOf[meal.Ids.Carbs]));
        }

        return changes;

        CarbIntake? UnsentCarbs(GlookoDose meal, double units) =>
            meal.IdsWith(units).Carbs is var key && !sentCarbs.Contains(key) ? carbRows.GetValueOrDefault(key) : null;

        // A row with a value that no bolus of this time has can be a row of any of them that a person changed.
        CarbIntake? OnlyCarbsAt(DateTime at, double value, IReadOnlyList<GlookoDose> doses)
        {
            var unsentRows = unsentCarbsAt[at].ToList();
            var fitting = unsentRows.Where(row => row.Carbs == value).Take(2).ToList();
            return fitting.Count == 1 && unsentRows.TrueForAll(row => doses.Any(dose => dose.Carbs == row.Carbs))
                ? fitting[0]
                : null;
        }
    }

    /// <summary>As <see cref="Find"/>, for the basal doses of a pen.</summary>
    public static List<ChangedRecord<BasalInjection>> FindBasals(
        IReadOnlyList<GlookoDose> answer, (DateTime From, DateTime To) window,
        IReadOnlyList<BasalInjection> basals, IReadOnlyList<BasalInjection> storedBasals)
    {
        var basalOf = ByDoseId(basals);
        return
        [
            .. Compare(answer, window, storedBasals, row => row.Units, isOfOtherFeed: _ => false)
                .Where(pair => pair is { Changed: not null, Stored: not null } && basalOf.ContainsKey(pair.Changed.Ids.Insulin))
                .Select(pair => new ChangedRecord<BasalInjection>(
                    [KeyOf(pair.Stored!)!], pair.Stored!.Units, basalOf[pair.Changed!.Ids.Insulin])),
        ];
    }

    /// <summary>Doses of one time that could each be one another's row, with the one that is not stored and the row that is not sent.</summary>
    /// <param name="AtOneTime">Every dose of that time.</param>
    /// <param name="Group">Those of it with the same carbs, or with the same insulin of a pen.</param>
    private sealed record Compared<TRow>(
        IReadOnlyList<GlookoDose> AtOneTime, IEnumerable<GlookoDose> Group, GlookoDose? Changed, TRow? Stored);

    /// <summary>The groups of doses in which at most one dose is not stored, and no stored row is left over.</summary>
    private static IEnumerable<Compared<TRow>> Compare<TRow>(
        IReadOnlyList<GlookoDose> answer, (DateTime From, DateTime To) window, IReadOnlyList<TRow> storedRows,
        Func<TRow, double> amountOf, Func<TRow, bool> isOfOtherFeed)
        where TRow : class, IV4Record, ISyncIdentified
    {
        var sent = answer.Select(dose => dose.Ids.Insulin).ToHashSet(StringComparer.Ordinal);
        var storedIds = storedRows.Select(DoseIdOf).OfType<string>().ToHashSet(StringComparer.Ordinal);
        var unsentByDay = storedRows
            .Where(row => DoseIdOf(row) is { } id && !sent.Contains(id))
            .ToLookup(row => row.Timestamp.Date);

        foreach (var atOneTime in answer.DistinctBy(dose => dose.Ids.Insulin).GroupBy(dose => dose.RawTime))
        {
            if (atOneTime.Key <= window.From || atOneTime.Key >= window.To)
                continue;

            List<GlookoDose> doses = [.. atOneTime];
            var at = doses[0].At;
            var unsentRows = Enumerable.Range(-2, 5)
                .SelectMany(days => unsentByDay[at.Date.AddDays(days)])
                .Where(row => (row.Timestamp - at).Duration() <= Reach)
                .ToList();
            if (unsentRows.Exists(row => row.Timestamp == at && !isOfOtherFeed(row) && !doses.Exists(dose => IsRowOf(row, dose))))
                continue;

            foreach (var group in doses.GroupBy(dose => (dose.Carbs, dose.Pen)))
            {
                var notStored = group.Where(dose => !storedIds.Contains(dose.Ids.Insulin)).Take(2).ToList();
                var rows = unsentRows.Where(row => IsRowOf(row, group.First())).Take(2).ToList();
                if (group.First().Complete && notStored.Count <= 1 && rows.Count <= notStored.Count)
                    yield return new Compared<TRow>(doses, group, notStored.SingleOrDefault(), rows.SingleOrDefault());
            }
        }

        // Whether the id of a row is the one a dose would have with the row's amount.
        bool IsRowOf(TRow row, GlookoDose dose) => dose.IdsWith(amountOf(row)).Insulin == DoseIdOf(row);
    }

    /// <summary>Whether a row comes from the feed of extended boluses, which an answer does not hold.</summary>
    private static bool IsExtended(Bolus row) => row.BolusType is BolusType.Dual or BolusType.Square;

    /// <summary>The id a stored row is matched by. A row from before the sync key was written has only its legacy id.</summary>
    private static string? KeyOf<T>(T row) where T : IV4Record, ISyncIdentified => row.SyncIdentifier ?? row.LegacyId;

    /// <summary>The id of the dose that a record or a row holds now (<see cref="GlookoDoseIds"/>).</summary>
    public static string? DoseIdOf<T>(T row) where T : IV4Record, ISyncIdentified =>
        KeyOf(row) is { } key ? GlookoV4TreatmentMapper.DoseIdOfKey(key) : null;

    /// <summary>
    /// Takes the legacy id off each record whose legacy id is on the stored row of another bolus. A changed row keeps
    /// its legacy id, so a later bolus with the first amount would find its id taken and would not be stored.
    /// </summary>
    public static void DropTakenLegacyIds<T>(IReadOnlyList<T> records, IReadOnlyList<T> stored)
        where T : IV4Record, ISyncIdentified
    {
        var keyByLegacyId = stored
            .Where(row => row.LegacyId is not null)
            .GroupBy(row => row.LegacyId!, StringComparer.Ordinal)
            .ToDictionary(rows => rows.Key, rows => DoseIdOf(rows.First()), StringComparer.Ordinal);
        foreach (var record in records)
        {
            if (record.LegacyId is { } legacyId && keyByLegacyId.TryGetValue(legacyId, out var key) && key != DoseIdOf(record))
                record.LegacyId = null;
        }
    }

    /// <summary>
    /// Takes the group off each of <paramref name="records"/> that has a stored row, which then stays in the group of its
    /// row, for a run that publishes only the boluses or only the carbs. The group of a record follows from the amount of
    /// the bolus, so with another amount the one half would leave the other, and the meal would be two treatments.
    /// </summary>
    public static void LeaveInStoredGroups<T>(
        IReadOnlyList<T> records, IReadOnlyList<T> stored, IReadOnlyList<ChangedRecord<T>> changed)
        where T : IV4Record, ISyncIdentified
    {
        var keys = stored.Select(row => KeyOf(row))
            .Concat(changed.Select(change => change.Record.SyncIdentifier))
            .OfType<string>().ToHashSet(StringComparer.Ordinal);
        foreach (var record in records)
        {
            if (record.SyncIdentifier is { } key && keys.Contains(key))
                record.CorrelationId = null;
        }
    }

    private static Dictionary<string, T> ByDoseId<T>(IEnumerable<T> records) where T : IV4Record, ISyncIdentified =>
        records.Where(record => record.SyncIdentifier is not null)
            .GroupBy(record => DoseIdOf(record)!, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.Last(), StringComparer.Ordinal);
}
