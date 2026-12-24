using Microsoft.EntityFrameworkCore;
using Nocturne.Core.Contracts.Treatments;
using Nocturne.Core.Models;
using Nocturne.Infrastructure.Data;
using Nocturne.Infrastructure.Data.Mappers.V4;

namespace Nocturne.API.Services.V4;

/// <summary>
/// The meals of a pull that Nightscout split on their <c>preBolus</c> after they were stored as one record. Nightscout
/// keeps the insulin under the meal's id and puts the carbs in a document of their own, at the time
/// <see cref="PreBolusSplit.CarbsAt(string?, double?, long)"/> gives, which names the meal by nothing else.
/// </summary>
/// <remarks>
/// The two documents need not come in one read. The meal therefore keeps the carbs it is stored with until the record
/// of the carbs document is stored, so that they count once at every moment. They are marked for it
/// (<see cref="StoredFingerprint.KeptForSplit"/>), and only marked carbs are given up for a document that comes later.
/// Nightscout drops the carbs of an edited meal without a document for them, and those stay as well: the pull cannot tell
/// the two apart.
/// </remarks>
/// <param name="Waiting">The mark of each meal whose carbs document is not stored and not in the batch, by its legacy id.</param>
/// <param name="Halves">The meals whose carbs document is stored or in the batch.</param>
internal sealed record SplitMeals(IReadOnlyDictionary<string, string> Waiting, IReadOnlyList<SplitMeals.Half> Halves)
{
    /// <param name="Meal">The legacy id of the meal.</param>
    /// <param name="Carbs">The legacy id of its carbs document.</param>
    /// <param name="Index">The place of the carbs document in the batch, or null for one stored before.</param>
    /// <param name="MealInBatch">Whether the batch writes the meal too.</param>
    /// <param name="Mark">What the meal's carbs carry while they wait for the document.</param>
    internal sealed record Half(string Meal, string Carbs, int? Index, bool MealInBatch, string Mark);

    public static SplitMeals None { get; } = new(new Dictionary<string, string>(), []);

    /// <summary>The meals whose carbs stay for now: those that wait, and those whose half is among <paramref name="rejected"/>.</summary>
    public IEnumerable<KeyValuePair<string, string>> Keeping(Func<int, bool> rejected) =>
        Waiting.Concat(Halves.Where(h => h.Index is { } index && rejected(index)).Select(h => KeyValuePair.Create(h.Meal, h.Mark)).DistinctBy(h => h.Key));

    /// <summary>The halves that are stored once the batch is, without those among <paramref name="rejected"/>.</summary>
    public IReadOnlyList<Half> Stored(Func<int, bool> rejected) =>
        [.. Halves.Where(h => h.Index is not { } index || !rejected(index))];

    /// <param name="db">The context to read through.</param>
    /// <param name="writing">The treatments the batch writes, each with its place in it.</param>
    /// <param name="holdsCarbs">Whether carbs are stored under a legacy id.</param>
    /// <param name="ct">Cancels the reads.</param>
    public static async Task<SplitMeals> ReadAsync(
        NocturneDbContext db, IReadOnlyList<(int Index, Treatment Treatment)> writing, Func<string, bool> holdsCarbs,
        CancellationToken ct)
    {
        var keyed = writing.Where(w => w.Treatment is { Id.Length: > 0, IsValid: not false, UnreadDoses: UnreadDoses.None }).ToList();
        var halves = keyed.Where(w => IsCarbsHalf(w.Treatment)).ToList();
        var meals = keyed
            .Where(w => w.Treatment is { Insulin: > 0, Carbs: not > 0 } && holdsCarbs(w.Treatment.Id!))
            .Select(w => (Id: w.Treatment.Id!, w.Treatment.DataSource, w.Treatment.EventType,
                At: PreBolusSplit.CarbsAt(w.Treatment.EventType, w.Treatment.PreBolus, w.Treatment.Mills)))
            .Where(w => w.At is not null)
            .ToList();
        if (halves.Count == 0 && meals.Count == 0)
            return None;

        var found = new List<Half>();
        var waiting = new Dictionary<string, string>(StringComparer.Ordinal);
        DateTime[] times = [.. meals.Select(m => m.At!.Value.ToUtcDateTime()).Distinct()];
        var storedHalves = times.Length == 0
            ? []
            : await db.CarbIntakes.AsNoTracking()
                .Where(c => times.Contains(c.Timestamp) && c.LegacyId != null && c.Carbs > 0)
                .Select(c => new { LegacyId = c.LegacyId!, c.Timestamp, c.DataSource })
                .ToListAsync(ct);
        foreach (var meal in meals)
        {
            var mark = StoredFingerprint.KeptForSplit(meal.EventType, meal.At!.Value);
            if (halves.FirstOrDefault(h => h.Treatment.Mills == meal.At && SameKind(h.Treatment.EventType, meal.EventType)) is { Treatment: { } half } sent)
                found.Add(new Half(meal.Id, half.Id!, sent.Index, MealInBatch: true, mark));
            else if (storedHalves.Find(c => c.Timestamp == meal.At!.Value.ToUtcDateTime() && c.DataSource == meal.DataSource
                && LegacyIdCase.Stored(c.LegacyId) != meal.Id) is { } stored)
                found.Add(new Half(meal.Id, stored.LegacyId, Index: null, MealInBatch: true, mark));
            else
                waiting[meal.Id] = mark;
        }

        var written = keyed.Select(w => w.Treatment.Id!).ToHashSet(StringComparer.Ordinal);
        found.AddRange((await WaitingForAsync(db, halves, ct)).Where(h => !written.Contains(h.Meal)));
        return new SplitMeals(waiting, found);
    }

    /// <summary>The stored meals, still with their carbs, that <paramref name="halves"/> are the carbs of.</summary>
    private static async Task<List<Half>> WaitingForAsync(
        NocturneDbContext db, List<(int Index, Treatment Treatment)> halves, CancellationToken ct)
    {
        if (halves.Count == 0)
            return [];

        var byMark = halves.ToLookup(h => StoredFingerprint.KeptForSplit(h.Treatment.EventType, h.Treatment.Mills), StringComparer.Ordinal);
        string[] marks = [.. byMark.Select(m => m.Key)];
        var waiting = await db.CarbIntakes.AsNoTracking()
            .Where(c => c.LegacyId != null && c.UpstreamFingerprint != null && marks.Contains(c.UpstreamFingerprint))
            .Select(c => new { LegacyId = c.LegacyId!, Mark = c.UpstreamFingerprint! })
            .ToListAsync(ct);
        return
        [
            .. waiting.SelectMany(c => byMark[c.Mark].Take(1)
                .Select(h => new Half(LegacyIdCase.Stored(c.LegacyId)!, h.Treatment.Id!, h.Index, MealInBatch: false, c.Mark))),
        ];
    }

    private static bool IsCarbsHalf(Treatment treatment) =>
        PreBolusSplit.IsMealEventType(treatment.EventType?.Trim()) && treatment is { Carbs: > 0, Insulin: not > 0, Mills: > 0 };

    private static bool SameKind(string? one, string? other) =>
        string.Equals(one?.Trim(), other?.Trim(), StringComparison.OrdinalIgnoreCase);
}
