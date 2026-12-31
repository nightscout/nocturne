using System.Text.Json;
using Microsoft.Extensions.Logging;
using Nocturne.Connectors.Core.Models;
using Nocturne.Connectors.Tidepool.Configurations;
using Nocturne.Connectors.Tidepool.Models;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Connectors;
using Nocturne.Core.Models.V4;
using Nocturne.Connectors.Core.Utilities;
using BolusType = Nocturne.Core.Models.V4.BolusType;

namespace Nocturne.Connectors.Tidepool.Mappers;

public class TidepoolV4TreatmentMapper(ILogger logger, string connectorSource)
{
    private static readonly ConnectorLegacyIds LegacyIds = ConnectorLegacyIds.For<TidepoolConnectorConfiguration>();

    /// <summary>The bolus subtype Tidepool gives a bolus an AID system delivered (Loop, Omnipod 5, Control-IQ).</summary>
    private const string AutomatedSubType = "automated";

    private readonly string _connectorSource = connectorSource ?? throw new ArgumentNullException(nameof(connectorSource));
    private readonly ILogger _logger = logger ?? throw new ArgumentNullException(nameof(logger));

    /// <summary>
    /// How far a food can be from a wizard of the same carbs and still repeat them. Another amount can be a second snack,
    /// so both then count.
    /// </summary>
    internal static readonly TimeSpan SameMealWindow = TimeSpan.FromMinutes(5);

    /// <remarks>
    /// An amount of 0 is mapped too. It says that a record stored with more was corrected, and is nothing to store otherwise.
    /// </remarks>
    public TidepoolTreatments MapTreatments(TidepoolBolus[]? boluses, TidepoolFood[]? foods)
    {
        var mappedBoluses = Mapped(boluses, "bolus", bolus => bolus.Time, bolus => bolus.Id, MapBolus);
        var mappedCarbs = Mapped(foods, "food", food => food.Time, food => food.Id, MapCarbs);
        var batches = new List<DecompositionBatch>();

        // The copies Tidepool holds of one dose or food are in one group, since any of them can be the one that counts.
        // The first of the copies stands for them until each has its group.
        var doses = mappedBoluses
            .Where(b => b.Mapped.Insulin > 0)
            .GroupBy(b => (Time: b.Source.Time!.Value, b.Mapped.Insulin))
            .Select(copies => copies.OrderBy(b => b.Source.Id, StringComparer.Ordinal).ToList())
            .ToList();
        var bolusByTime = doses
            .GroupBy(copies => copies[0].Source.Time!.Value)
            .ToDictionary(g => g.Key, g => g.MaxBy(copies => copies[0].Mapped.Insulin)![0].Mapped);
        var bolusById = doses
            .SelectMany(copies => copies.Select(b => (b.Source.Id, copies[0].Mapped)))
            .Where(b => !string.IsNullOrEmpty(b.Id))
            .DistinctBy(b => b.Id)
            .ToDictionary(b => b.Id!, b => b.Mapped, StringComparer.Ordinal);

        var given = mappedCarbs.Where(c => c.Mapped.Carbs > 0).ToList();
        var foodsGiven = CopiesOf([.. given.Where(c => !IsWizard(c.Source))]);
        foreach (var copies in foodsGiven)
        {
            if (copies.Select(food => bolusByTime.GetValueOrDefault(food.Source.Time!.Value)).FirstOrDefault(b => b is not null) is { } bolus)
                copies[0].Mapped.CorrelationId = bolus.CorrelationId = Batch(copies.Select(food => food.Source.Id).Min(StringComparer.Ordinal));
        }

        var wizards = CopiesOf([.. given.Where(c => IsWizard(c.Source))]);
        foreach (var (wizard, carbs) in wizards.SelectMany(copies => copies))
        {
            var bolus = BolusIdOf(wizard) is { } id && bolusById.TryGetValue(id, out var named)
                ? named
                : bolusByTime.GetValueOrDefault(wizard.Time!.Value);
            if (bolus is not null)
                carbs.CorrelationId = bolus.CorrelationId ??= Batch(wizard.Id);
        }

        foreach (var copies in doses)
            copies.ForEach(copy => copy.Mapped.CorrelationId = copies[0].Mapped.CorrelationId);
        foreach (var copies in foodsGiven.Concat(wizards))
        {
            var group = copies.Select(copy => copy.Mapped.CorrelationId).FirstOrDefault(id => id is not null);
            copies.ForEach(copy => copy.Mapped.CorrelationId = group);
        }

        var (namedWizards, namedFoods) = (Named(wizards), Named(foodsGiven));

        return new TidepoolTreatments([.. mappedBoluses.Select(b => b.Mapped)], [.. mappedCarbs.Select(c => c.Mapped)], batches)
        {
            CarbsInExchanges = (foods ?? []).Count(food => food is { Time: not null } && IsInExchanges(food)),
            Wizards = namedWizards,
            Foods = namedFoods,
            MealEntries = MealEntriesOf(namedWizards, namedFoods),
        };

        Guid Batch(string? sourceId)
        {
            var batch = new DecompositionBatch
            {
                Id = LegacyIds.GroupOf(sourceId),
                Source = LegacyIds.Prefix,
                SourceRecordId = sourceId,
            };
            batches.Add(batch);
            return batch.Id;
        }
    }

    /// <summary>
    /// <paramref name="foods"/> as the entries they are copies of, by the rule the store joins such copies by: the same
    /// carbs within <see cref="DuplicateMatchingWindow"/>.
    /// </summary>
    private static List<List<(TidepoolFood Source, CarbIntake Mapped)>> CopiesOf(List<(TidepoolFood Source, CarbIntake Mapped)> foods)
    {
        var entries = new List<List<(TidepoolFood Source, CarbIntake Mapped)>>();
        foreach (var food in foods.OrderBy(f => f.Mapped.Timestamp).ThenBy(f => f.Source.Id, StringComparer.Ordinal))
        {
            var copies = Enumerable.Reverse(entries)
                .TakeWhile(entry => food.Mapped.Timestamp - entry[0].Mapped.Timestamp <= DuplicateMatchingWindow.Width)
                .FirstOrDefault(entry => entry.TrueForAll(copy => IsAboutAsMuch(copy.Mapped, food.Mapped)));
            if (copies is null)
                entries.Add([food]);
            else
                copies.Add(food);
        }

        return entries;
    }

    private static bool IsAboutAsMuch(CarbIntake carbs, CarbIntake other) =>
        PumpStep.Within(carbs.Carbs, other.Carbs, DuplicateMatchingWindow.CarbsTolerance);

    /// <summary>
    /// The boluses of <paramref name="boluses"/>. <see cref="MapTreatments"/> leaves out one with no amount that can be read,
    /// and one that gave something at no time.
    /// </summary>
    public static IReadOnlyList<FeedRecord> BolusRecords(TidepoolBolus[]? boluses) =>
    [
        .. (boluses ?? []).OfType<TidepoolBolus>().Select(bolus => new FeedRecord(
            UnreadRecord.KeyOf("bolus", string.IsNullOrEmpty(bolus.Id) ? bolus.Time?.ToUniversalTime().Ticks : bolus.Id),
            bolus.Time?.ToUniversalTime(),
            IsUnread: AmountOf(bolus) is not { } amount || (bolus.Time is null && amount > 0))),
    ];

    private static double? AmountOf(TidepoolBolus bolus) =>
        bolus.Normal is null && bolus.Extended is null
            ? null
            : (bolus.Normal ?? 0) + (bolus.Extended ?? 0) is >= 0 and var total ? total : null;

    /// <summary>
    /// The foods that repeat the carbs of a wizard, one for each, with their copies. Such a food joins the group of the wizard.
    /// </summary>
    private static List<MealEntry> MealEntriesOf(List<List<CarbIntake>> wizards, List<List<CarbIntake>> foods)
    {
        var entries = new List<MealEntry>();
        foreach (var (wizard, food) in MealsOf(wizards, foods))
        {
            food.ForEach(copy => copy.CorrelationId = wizard[0].CorrelationId ?? copy.CorrelationId);
            var first = EntryOf(food.Find(copy => Repeats(copy, wizard))!, wizard);
            entries.AddRange(food.Select(copy => copy.LegacyId == first.LegacyId
                ? first
                : first with { LegacyId = copy.LegacyId!, CopyOf = first.LegacyId }));
        }

        return entries;
    }

    /// <summary>Each wizard that a food repeats, with that food.</summary>
    private static List<(List<CarbIntake> Wizard, List<CarbIntake> Food)> MealsOf(List<List<CarbIntake>> wizards, List<List<CarbIntake>> foods)
    {
        var free = foods.ToList();
        var meals = new List<(List<CarbIntake>, List<CarbIntake>)>();
        // Both in the order of time, so that no wizard takes the only food of a later one.
        foreach (var wizard in wizards)
        {
            if (free.Find(copies => copies.Exists(food => Repeats(food, wizard))) is not { } food)
                continue;

            free.Remove(food);
            meals.Add((wizard, food));
        }

        return meals;
    }

    /// <summary>
    /// The records of <paramref name="entries"/> that have an id, each once. Those without one share one key, which would make
    /// a food its own wizard.
    /// </summary>
    private static List<List<CarbIntake>> Named(List<List<(TidepoolFood Source, CarbIntake Mapped)>> entries)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        return
        [
            .. entries.Select(copies => copies.Select(copy => copy.Mapped)
                    .Where(record => record.SyncIdentifier is not null && seen.Add(record.LegacyId!)).ToList())
                .Where(copies => copies.Count > 0),
        ];
    }

    /// <summary>
    /// <paramref name="treatments"/> with the carbs that a person deleted, as copies of a food or of a wizard there or as entries
    /// of their own: what repeats them is then the meal that the person deleted, also when Tidepool no longer gives them.
    /// </summary>
    /// <remarks>
    /// Of a meal that counted twice the person can have kept one half: a food for a wizard, or a wizard for a food. A deleted food
    /// then holds back nothing, and a deleted wizard holds back its copies and not its food. What stayed beside the deleted
    /// record is that half when the two are paired, and is another meal otherwise.
    /// </remarks>
    internal static TidepoolTreatments WithDeleted(TidepoolTreatments treatments, IReadOnlyList<DeletedCarbs> deleted)
    {
        var (wizards, foods) = WithRecords(treatments.Wizards, treatments.Foods, deleted.Select(row => row.Carbs));
        var stayed = WithRecords(wizards, foods, deleted.SelectMany(row => row.Stayed).DistinctBy(row => row.LegacyId));
        var meals = MealsOf(stayed.Wizards, stayed.Foods);
        var ofKeptMeals = deleted.Where(row => row.Stayed.Any(other => meals.Exists(meal =>
                (Has(meal.Food, other) && Has(meal.Wizard, row.Carbs)) || (Has(meal.Food, row.Carbs) && Has(meal.Wizard, other)))))
            .Select(row => row.Carbs.LegacyId).ToHashSet();
        foods.ForEach(copies => copies.RemoveAll(copy => ofKeptMeals.Contains(copy.LegacyId)));

        var entries = MealEntriesOf(wizards, foods);
        var deletedFoods = entries.IntersectBy(deleted.Select(row => row.Carbs.LegacyId), entry => entry.LegacyId)
            .Select(entry => entry.CopyOf ?? entry.LegacyId).ToHashSet(StringComparer.Ordinal);
        return treatments with
        {
            Wizards = wizards,
            Foods = foods,
            MealEntries =
            [
                .. entries.Select(entry => entry with
                {
                    Kept = entry.Boluses.Any(wizard => ofKeptMeals.Contains(wizard.LegacyId))
                        && !deletedFoods.Contains(entry.CopyOf ?? entry.LegacyId),
                }),
            ],
        };

        static bool Has(List<CarbIntake> copies, CarbIntake row) => copies.Exists(copy => copy.LegacyId == row.LegacyId);
    }

    /// <summary>
    /// <paramref name="wizards"/> and <paramref name="foods"/> in the order of time with those of <paramref name="records"/> that
    /// they lack, each as a copy or as an entry of its own.
    /// </summary>
    private static (List<List<CarbIntake>> Wizards, List<List<CarbIntake>> Foods) WithRecords(
        IEnumerable<IReadOnlyList<CarbIntake>> wizards, IEnumerable<IReadOnlyList<CarbIntake>> foods, IEnumerable<CarbIntake> records)
    {
        var (allWizards, allFoods) = (wizards.Select(copies => copies.ToList()).ToList(), foods.Select(copies => copies.ToList()).ToList());
        var held = allWizards.Concat(allFoods).SelectMany(copies => copies).Select(copy => copy.LegacyId).ToHashSet();
        foreach (var carbs in records.Where(carbs => !held.Contains(carbs.LegacyId)).OrderByDescending(NamesItsGroup)
                     .ThenBy(carbs => carbs.Timestamp).ThenBy(carbs => carbs.LegacyId, StringComparer.Ordinal))
        {
            // As near to a food as to a wizard, it is taken for the food.
            var copies = allFoods.Concat(allWizards)
                .Where(copies => DistanceTo(carbs, copies) <= DuplicateMatchingWindow.Width && copies.TrueForAll(copy => IsAboutAsMuch(carbs, copy)))
                .MinBy(copies => DistanceTo(carbs, copies));
            if (copies is not null)
                copies.Add(carbs);
            else
                (NamesItsGroup(carbs) ? allWizards : allFoods).Add([carbs]);
        }

        return ([.. allWizards.OrderBy(copies => copies[0].Timestamp)], [.. allFoods.OrderBy(copies => copies[0].Timestamp)]);
    }

    /// <summary>
    /// Whether stored <paramref name="carbs"/> gave their id to the group of a bolus. The first wizard of a bolus does, and a food
    /// only at the very time of one. Nothing else that is stored tells the two apart, so any other wizard is taken for a food.
    /// </summary>
    private static bool NamesItsGroup(CarbIntake carbs) =>
        carbs.LegacyId is not null && LegacyIds.SourceIdOf(carbs.LegacyId) is { } id && carbs.CorrelationId == LegacyIds.GroupOf(id);

    private static TimeSpan DistanceTo(CarbIntake carbs, IReadOnlyList<CarbIntake> copies) =>
        copies.Min(copy => (carbs.Timestamp - copy.Timestamp).Duration());

    private static bool IsBeside(CarbIntake food, CarbIntake wizard) =>
        (food.Timestamp - wizard.Timestamp).Duration() <= SameMealWindow;

    /// <summary>Whether <paramref name="food"/> repeats the carbs of one of the copies of a wizard.</summary>
    private static bool Repeats(CarbIntake food, IReadOnlyList<CarbIntake> wizard) =>
        wizard.Any(copy => IsBeside(food, copy) && Math.Abs(food.Carbs - copy.Carbs) < 0.01);

    /// <summary>
    /// The entry of carbs that are stored and that Tidepool no longer has, when they are of a meal of <paramref name="treatments"/>:
    /// a copy of a food or of a wizard there, or a food that repeats a wizard. An amount that a person changed says nothing of
    /// what it was.
    /// </summary>
    internal static MealEntry? EntryOfStored(CarbIntake stored, TidepoolTreatments treatments)
    {
        var edited = stored.EditedFields?.Contains(nameof(CarbIntake.Carbs)) == true;
        var food = treatments.MealEntries.GroupBy(entry => entry.CopyOf ?? entry.LegacyId)
            .Select(copies => (Entry: copies.First(), Copies: copies.Select(RecordOf).ToList()))
            .Where(food => IsCopyOf(food.Copies)).OrderBy(food => DistanceTo(stored, food.Copies)).FirstOrDefault();
        var own = treatments.Wizards.Where(IsCopyOf).MinBy(copies => DistanceTo(stored, copies));
        if (food.Entry is not null && (own is null || DistanceTo(stored, food.Copies) <= DistanceTo(stored, own)))
            return food.Entry with { LegacyId = stored.LegacyId!, CopyOf = food.Entry.CopyOf ?? food.Entry.LegacyId };
        if (own is not null)
            return EntryOf(stored, own) with { CopyOf = own[0].LegacyId };

        return treatments.Wizards.FirstOrDefault(copies => edited ? copies.Any(copy => IsBeside(stored, copy)) : Repeats(stored, copies))
            is { } wizard
            ? EntryOf(stored, wizard)
            : null;

        CarbIntake RecordOf(MealEntry entry) => treatments.Foods.SelectMany(copies => copies).First(carbs => carbs.LegacyId == entry.LegacyId);

        bool IsCopyOf(IReadOnlyList<CarbIntake> copies) =>
            DistanceTo(stored, copies) <= DuplicateMatchingWindow.Width && (edited || copies.All(copy => IsAboutAsMuch(stored, copy)));
    }

    private static MealEntry EntryOf(CarbIntake food, IReadOnlyList<CarbIntake> wizard) =>
        new(food.LegacyId!, food.Carbs, Deleted: false,
            [
                .. wizard.Select((copy, index) => new MealBolus(copy.LegacyId!, NamesCarbs: true, Deleted: false)
                {
                    CopyOf = index == 0 ? null : wizard[0].LegacyId,
                }),
            ]);

    private List<(TSource Source, TRecord Mapped)> Mapped<TSource, TRecord>(
        TSource[]? records, string kind, Func<TSource, DateTime?> timeOf, Func<TSource, string?> idOf, Func<TSource, TRecord?> map)
        where TSource : class
        where TRecord : class
    {
        var mapped = new List<(TSource, TRecord)>();
        foreach (var record in ConnectorFaults.NonNullRecords(records, _logger, _connectorSource, $"Tidepool {kind}")
                     .Where(record => timeOf(record).HasValue))
        {
            try
            {
                if (map(record) is { } result)
                    mapped.Add((record, result));
            }
            catch (Exception ex) when (ConnectorFaults.IsMalformedRecord(ex))
            {
                _logger.LogWarning(ex, "Skipped malformed Tidepool {Kind} {Id}", kind, idOf(record));
            }
        }

        return mapped;
    }

    internal static string LegacyIdOf(string? id) => LegacyIds.Of(id);

    private static bool IsWizard(TidepoolFood food) => food.Type == TidepoolConstants.DataTypes.Wizard;

    private static string? BolusIdOf(TidepoolFood wizard) =>
        wizard.Bolus is { ValueKind: JsonValueKind.String } id ? id.GetString() : null;

    /// <summary>
    /// The key a later read of the record is written over this one by, for a record that has an id. Tidepool keeps the id
    /// of a record that is modified.
    /// </summary>
    private static string? SyncIdentifierOf(string? id) => string.IsNullOrEmpty(id) ? null : LegacyIds.Of(id);

    /// <summary>Any unit but grams, since only grams can be stored.</summary>
    private static bool IsInExchanges(TidepoolFood food) =>
        IsWizard(food) && food.CarbInput > 0
        && food.CarbUnits is { Length: > 0 } units && !units.Equals("grams", StringComparison.OrdinalIgnoreCase);

    private CarbIntake? MapCarbs(TidepoolFood food)
    {
        if ((IsWizard(food) ? food.CarbInput : food.Nutrition?.Carbohydrate?.Net) is not { } carbs || carbs < 0)
            return null;

        if (IsInExchanges(food))
            return null;

        return new CarbIntake
        {
            Timestamp = food.Time!.Value.ToUniversalTime(),
            LegacyId = LegacyIds.Of(food.Id),
            SyncIdentifier = SyncIdentifierOf(food.Id),
            Device = _connectorSource,
            Carbs = carbs,
        };
    }

    private Bolus? MapBolus(TidepoolBolus bolus)
    {
        if (AmountOf(bolus) is not { } totalInsulin) return null;

        var timestamp = bolus.Time!.Value.ToUniversalTime();

        BolusType bolusType;
        if (string.Equals(bolus.SubType, "dual/square", StringComparison.OrdinalIgnoreCase)
            || (bolus.Normal.HasValue && bolus.Normal > 0 && bolus.Extended.HasValue && bolus.Extended > 0))
        {
            bolusType = BolusType.Dual;
        }
        else if (string.Equals(bolus.SubType, "square", StringComparison.OrdinalIgnoreCase)
            || (bolus.Extended.HasValue && bolus.Extended > 0))
        {
            bolusType = BolusType.Square;
        }
        else
        {
            bolusType = BolusType.Normal;
        }

        double? durationMinutes = bolus.Duration.HasValue
            ? bolus.Duration.Value.TotalMinutes
            : null;

        return new Bolus
        {
            Timestamp = timestamp,
            LegacyId = LegacyIds.Of(bolus.Id),
            SyncIdentifier = SyncIdentifierOf(bolus.Id),
            Device = _connectorSource,
            Insulin = totalInsulin,
            BolusType = bolusType,
            Automatic = string.Equals(bolus.SubType, AutomatedSubType, StringComparison.OrdinalIgnoreCase),
            Duration = durationMinutes,
            ImmediateInsulin = bolusType is BolusType.Dual ? bolus.Normal : null,
        };
    }
}

/// <summary>The treatments of one read of Tidepool.</summary>
public sealed record TidepoolTreatments(
    List<Bolus> Boluses, List<CarbIntake> CarbIntakes, List<DecompositionBatch> Batches)
{
    /// <summary>The wizards with carbs, each with its copies.</summary>
    public IReadOnlyList<IReadOnlyList<CarbIntake>> Wizards { get; init; } = [];

    /// <summary>The foods with carbs, each with its copies.</summary>
    public IReadOnlyList<IReadOnlyList<CarbIntake>> Foods { get; init; } = [];

    /// <summary>The foods that repeat the carbs of a wizard, for <see cref="MealCarbs"/>.</summary>
    public IReadOnlyList<MealEntry> MealEntries { get; init; } = [];

    /// <summary>How many wizards were left out because their carbs are not in grams.</summary>
    public int CarbsInExchanges { get; init; }
}
