using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models.V4;

namespace Nocturne.Connectors.Glooko.Mappers;

/// <summary>The ids that a bolus and its carbs are stored under.</summary>
public readonly record struct GlookoDoseIds(string Bolus, string Carbs);

/// <summary>A bolus of an answer as the ids of its rows are made from it, whether or not its dose is known.</summary>
/// <param name="RawTime">The time as Glooko sent it, which the ids hold.</param>
/// <param name="At">The corrected time.</param>
/// <param name="Carbs">The carbs of the bolus, which the ids hold.</param>
/// <param name="Automatic">Whether it came in the automatic series.</param>
/// <param name="Ids">The ids of its rows.</param>
/// <param name="UnitsWhileUnknown">The amount in the ids of its carbs from before Glooko sent the delivered amount.</param>
/// <param name="IdsWith">The ids its rows would have with another amount.</param>
public sealed record GlookoDose(
    DateTime RawTime, DateTime At, double Carbs, bool Automatic, GlookoDoseIds Ids, double UnitsWhileUnknown,
    Func<double, GlookoDoseIds> IdsWith);

/// <summary>The boluses of one answer.</summary>
/// <param name="Doses">Every live bolus that can be read.</param>
/// <param name="Unreadable">Whether the answer holds a bolus that cannot be read.</param>
public sealed record GlookoDoses(IReadOnlyList<GlookoDose> Doses, bool Unreadable);

/// <summary>
/// Finds the stored rows of boluses whose amount Glooko changed. The id of a row holds the amount, so a changed
/// bolus arrives under a new id and a publish would store it a second time.
/// </summary>
/// <remarks>
/// Glooko names no bolus, so a stored row and a new one are taken for one bolus only when nothing else can explain
/// them: at one time and with one carbs value, exactly one record of a complete answer is not stored, and exactly one
/// stored row is not in that answer. The id of that row must follow from the record with the amount the row
/// holds, which a row with an amount that a person changed fails. In every other case both rows stay: a
/// dose shown twice can be seen and deleted, and a dose that disappeared cannot be seen.
/// </remarks>
public static class GlookoChangedDoses
{
    /// <summary>
    /// How far from a bolus its row is looked for. The two hold one raw time, so only the time zone it was read in
    /// can part them.
    /// </summary>
    public static readonly TimeSpan Reach = TimeSpan.FromHours(26);

    /// <param name="answer">The boluses of the answer.</param>
    /// <param name="window">The raw times the answer is complete between. A bolus on its edge is left alone.</param>
    /// <param name="boluses">The boluses mapped from the answer.</param>
    /// <param name="carbs">The carb intakes mapped from the answer.</param>
    /// <param name="storedBoluses">The live boluses of the source within <see cref="Reach"/> of the answer's.</param>
    /// <param name="storedCarbs">As <paramref name="storedBoluses"/>, for its carb intakes.</param>
    public static (List<ChangedRecord<Bolus>> Boluses, List<ChangedRecord<CarbIntake>> Carbs) Find(
        IReadOnlyList<GlookoDose> answer, (DateTime From, DateTime To) window,
        IReadOnlyList<Bolus> boluses, IReadOnlyList<CarbIntake> carbs,
        IReadOnlyList<Bolus> storedBoluses, IReadOnlyList<CarbIntake> storedCarbs)
    {
        var changedBoluses = new List<ChangedRecord<Bolus>>();
        var changedCarbs = new List<ChangedRecord<CarbIntake>>();

        var sent = answer.Select(dose => dose.Ids.Bolus).ToHashSet(StringComparer.Ordinal);
        var bolusOf = BySyncKey(boluses);
        var carbsOf = BySyncKey(carbs);
        var storedKeys = storedBoluses.Select(row => KeyOf(row)).OfType<string>().ToHashSet(StringComparer.Ordinal);
        var storedCarbKeys = storedCarbs.Select(row => KeyOf(row)).OfType<string>().ToHashSet(StringComparer.Ordinal);
        var unsentByDay = storedBoluses
            .Where(row => KeyOf(row) is { } key && !sent.Contains(key))
            .ToLookup(row => row.Timestamp.Date);

        foreach (var group in answer.DistinctBy(dose => dose.Ids.Bolus).GroupBy(dose => (dose.RawTime, dose.Carbs)))
        {
            if (group.Key.RawTime <= window.From || group.Key.RawTime >= window.To)
                continue;

            var notStored = group.Where(dose => !storedKeys.Contains(dose.Ids.Bolus)).Take(2).ToList();
            if (notStored.Count != 1)
                continue;

            var dose = notStored[0];
            var rows = RowsNear(dose.At).Where(row => dose.IdsWith(row.Insulin).Bolus == KeyOf(row)).Take(2).ToList();
            if (rows.Count > 1 || (rows.Count == 1 && rows[0].Automatic != dose.Automatic))
                continue;

            if (rows.Count == 1 && bolusOf.TryGetValue(dose.Ids.Bolus, out var bolus))
                changedBoluses.Add(new ChangedRecord<Bolus>([KeyOf(rows[0])!], bolus));

            // With no bolus row, the carbs can still be stored from when the dose was unknown.
            List<string> carbKeys =
            [
                .. rows.Select(row => row.Insulin).Append(dose.UnitsWhileUnknown)
                    .Select(dose.IdsWith)
                    .Where(ids => !sent.Contains(ids.Bolus) && storedCarbKeys.Contains(ids.Carbs))
                    .Select(ids => ids.Carbs)
                    .Distinct(),
            ];
            if (carbKeys.Count == 1 && !storedCarbKeys.Contains(dose.Ids.Carbs)
                && carbsOf.TryGetValue(dose.Ids.Carbs, out var intake))
                changedCarbs.Add(new ChangedRecord<CarbIntake>(carbKeys, intake));
        }

        return (changedBoluses, changedCarbs);

        IEnumerable<Bolus> RowsNear(DateTime at) =>
            Enumerable.Range(-2, 5)
                .SelectMany(days => unsentByDay[at.Date.AddDays(days)])
                .Where(row => (row.Timestamp - at).Duration() <= Reach);
    }

    /// <summary>The id a stored row is matched by. A row from before the sync key was written has only its legacy id.</summary>
    private static string? KeyOf<T>(T row) where T : IV4Record, ISyncIdentified => row.SyncIdentifier ?? row.LegacyId;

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
            .ToDictionary(rows => rows.Key, rows => KeyOf(rows.First()), StringComparer.Ordinal);
        foreach (var record in records)
        {
            if (record.LegacyId is { } legacyId && keyByLegacyId.TryGetValue(legacyId, out var key) && key != KeyOf(record))
                record.LegacyId = null;
        }
    }

    private static Dictionary<string, T> BySyncKey<T>(IEnumerable<T> records) where T : ISyncIdentified =>
        records.Where(record => record.SyncIdentifier is not null)
            .GroupBy(record => record.SyncIdentifier!, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.Last(), StringComparer.Ordinal);
}
