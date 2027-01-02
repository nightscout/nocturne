using System.Globalization;
using Microsoft.Extensions.Logging;
using Nocturne.Connectors.Core.Models;
using Nocturne.Connectors.Core.Utilities;
using Nocturne.Connectors.Glooko.Configurations;
using Nocturne.Connectors.Glooko.Models;
using Nocturne.Core.Constants;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Connectors;
using Nocturne.Core.Models.V4;
using V4BolusType = Nocturne.Core.Models.V4.BolusType;

namespace Nocturne.Connectors.Glooko.Mappers;

public class GlookoV4TreatmentMapper(string connectorSource, GlookoTimeMapper timeMapper, ILogger logger)
{
    private static readonly ConnectorLegacyIds LegacyIds = ConnectorLegacyIds.For<GlookoConnectorConfiguration>();

    internal const string CarbsEventKind = "carbs_event";
    internal const string ExtendedCarbsKind = "extended_carbs";
    internal const string ExtendedBolusKind = "extended_bolus";
    internal const string InjectionBasalKind = "injection_basal";
    internal const string InjectionBolusKind = "injection_bolus";
    internal const string InsulinEventBasalKind = "insulin_event_basal";
    internal const string InsulinEventBolusKind = "insulin_event_bolus";
    private const string InsulinEventFeed = "insulin_event";
    private const string InjectionBolusSeries = "injectionBolus";
    private const string AutomaticBolusSeries = "automaticBolus";
    private const string DeliveredBolusSeries = "deliveredBolus";

    private readonly string _connectorSource = connectorSource ?? throw new ArgumentNullException(nameof(connectorSource));
    private readonly GlookoTimeMapper _timeMapper = timeMapper ?? throw new ArgumentNullException(nameof(timeMapper));
    private readonly ILogger _logger = logger ?? throw new ArgumentNullException(nameof(logger));

    /// <summary>
    /// The legacy id of the carb intake a V2 food is stored under. The sync writes the carb intake
    /// under it and attributes the food entry to the carb intake stored under it.
    /// </summary>
    /// <param name="occurrence">
    /// The rank of this food among the foods with no guid, the same time and the same carbs. 0 adds
    /// no suffix, so a food with no twin keeps the id it is stored under.
    /// </param>
    public static string FoodCarbIntakeLegacyId(string? foodGuid, DateTime foodDate, double carbs, int occurrence = 0) =>
        !string.IsNullOrEmpty(foodGuid) ? LegacyIds.Of("food", foodGuid)
        : occurrence == 0 ? LegacyIds.Hashed("food", foodDate.Ticks, $"carbs:{carbs}")
        : LegacyIds.Hashed("food", foodDate.Ticks, $"carbs:{carbs}", OccurrencePart(occurrence));

    /// <summary>
    /// The external entry id a V2 food entry is stored under. <paramref name="occurrence"/> is as
    /// for <see cref="FoodCarbIntakeLegacyId"/>.
    /// </summary>
    public static string FoodEntryExternalId(string? foodGuid, DateTime foodDate, double carbs, int occurrence = 0) =>
        !string.IsNullOrEmpty(foodGuid) ? foodGuid
        : occurrence == 0 ? LegacyIds.Of("food", foodDate.Ticks, carbs)
        : LegacyIds.Of("food", foodDate.Ticks, carbs, OccurrencePart(occurrence));

    /// <summary>
    /// The external entry id a V2 food with no guid is stored under while its carbs are unknown.
    /// <paramref name="occurrence"/> is its rank among the foods with no guid, the same time and the same name,
    /// those with unknown carbs first. Nothing else tells such foods apart, so one that Glooko sends in another
    /// answer than its twin can take the entry of the twin.
    /// </summary>
    public static string UnmeasuredFoodEntryExternalId(DateTime foodDate, string? foodName, int occurrence = 0) =>
        occurrence == 0
            ? LegacyIds.Hashed("food_unmeasured", foodDate.Ticks, $"name:{foodName?.Trim()}")
            : LegacyIds.Hashed("food_unmeasured", foodDate.Ticks, $"name:{foodName?.Trim()}", OccurrencePart(occurrence));

    /// <summary>
    /// <paramref name="id"/> trimmed, as the repository stores it, or the hash of all of it when the column cannot hold
    /// it. No longer id was ever stored, so none is stored twice for it.
    /// </summary>
    private static string Storable(string id, int length)
    {
        var trimmed = id.Trim();
        return trimmed.Length <= length ? trimmed : LegacyIds.Hashed(trimmed);
    }

    /// <summary>The id of the food of an entry, which the entry and the food catalog hold alike.</summary>
    private static string StorableFoodId(string id) =>
        Storable(id, Math.Min(ColumnLengths.ConnectorFoodEntry.ExternalFoodId, ColumnLengths.Food.ExternalId));

    /// <summary>
    /// The external entry id a V3 history food entry is stored under. The name is trimmed because
    /// the repository trims the id it stores. <paramref name="occurrence"/> is the rank of this food
    /// among the foods of its meal with no guid and the same trimmed name, and is 0 for a food with
    /// no twin.
    /// </summary>
    /// <param name="mealKey">
    /// The guid of the meal, or for a meal without one the legacy id of its carb intake
    /// (<see cref="MealCarbIntakeLegacyId"/>).
    /// </param>
    public static string V3FoodEntryExternalId(string? foodGuid, string? mealKey, string? foodName, int occurrence = 0) =>
        !string.IsNullOrEmpty(foodGuid)
            ? foodGuid
            : Storable(V3NamedFoodId(mealKey, foodName, occurrence), ColumnLengths.ConnectorFoodEntry.ExternalEntryId);

    /// <summary>
    /// The id that the same-named foods of all meals without a guid shared, for a food without one. It names the row
    /// one of them is stored in.
    /// </summary>
    private static string V3SharedFoodEntryId(string? foodName, int occurrence) => V3NamedFoodId(null, foodName, occurrence);

    private static string V3NamedFoodId(string? mealKey, string? foodName, int occurrence) =>
        occurrence == 0 ? $"v3meal_{mealKey}_{foodName?.Trim()}"
        : $"v3meal_{mealKey}_{foodName?.Trim()}_{OccurrencePart(occurrence)}";

    private static string OccurrencePart(int occurrence) => $"occurrence:{occurrence}";

    /// <summary>
    /// Ranks each item within its group, the items <paramref name="groupOf"/> gives the same key. An
    /// item with a null key is in no group and ranks 0. Ties in <paramref name="tiebreak"/> keep payload
    /// order. The ranks only move ids between the items of one group, so a group of one keeps its id.
    /// </summary>
    private static int[] Occurrences<T>(IReadOnlyList<T> items, Func<T, string?> groupOf, Comparison<T> tiebreak)
    {
        var ranks = new int[items.Count];
        var groups = Enumerable.Range(0, items.Count)
            .Where(i => groupOf(items[i]) is not null)
            .GroupBy(i => groupOf(items[i])!, StringComparer.Ordinal);

        foreach (var group in groups)
        {
            var rank = 0;
            foreach (var index in group.OrderBy(i => items[i], Comparer<T>.Create(tiebreak)))
                ranks[index] = rank++;
        }

        return ranks;
    }

    private static int FirstDifference(params int[] comparisons) => comparisons.FirstOrDefault(c => c != 0);

    private static int Compare(double? a, double? b) => (a ?? 0).CompareTo(b ?? 0);

    private static int TiebreakV2Foods(GlookoFood a, GlookoFood b) =>
        FirstDifference(
            string.CompareOrdinal(a.Description ?? a.Name, b.Description ?? b.Name),
            string.CompareOrdinal(a.Name, b.Name),
            string.CompareOrdinal(a.ExternalId, b.ExternalId),
            Compare(a.Protein, b.Protein),
            Compare(a.Fat, b.Fat),
            Compare(a.Calories, b.Calories),
            Compare(a.ServingQuantity, b.ServingQuantity),
            Compare(a.NumberOfServings, b.NumberOfServings),
            string.CompareOrdinal(a.ServingUnit, b.ServingUnit));

    private static int TiebreakV3Foods(GlookoV3HistoryFood a, GlookoV3HistoryFood b) =>
        FirstDifference(
            string.CompareOrdinal(a.Name, b.Name),
            string.CompareOrdinal(a.Brand, b.Brand),
            string.CompareOrdinal(a.ExternalId, b.ExternalId),
            Compare(a.Carbs, b.Carbs),
            Compare(a.Protein, b.Protein),
            Compare(a.Fat, b.Fat),
            Compare(a.Calories, b.Calories),
            Compare(a.ServingQuantity, b.ServingQuantity),
            Compare(a.NumberOfServings, b.NumberOfServings),
            string.CompareOrdinal(a.ServingUnit, b.ServingUnit));

    private readonly record struct MappableFood(
        GlookoFood Food, DateTime FoodDate, DateTime CorrectedDate, double? CarbValue, int Occurrence, IReadOnlyList<string> UnmeasuredEntryIds)
    {
        public string? NameKey => string.IsNullOrEmpty(Food.Guid) ? UnmeasuredFoodEntryExternalId(FoodDate, Food.Name) : null;

        public string EntryId => CarbValue is { } carbs
            ? FoodEntryExternalId(Food.Guid, FoodDate, carbs, Occurrence)
            : string.IsNullOrEmpty(Food.Guid) ? UnmeasuredEntryIds[0] : Food.Guid;

        /// <summary>Null for a food with no carbs to take in.</summary>
        public string? CarbIntakeLegacyId => CarbValue is > 0 and var carbs
            ? FoodCarbIntakeLegacyId(Food.Guid, FoodDate, carbs, Occurrence)
            : null;
    }

    /// <summary>
    /// The V2 foods that become a food entry, and a carb intake when they have carbs, with the occurrence
    /// each is stored under. Every V2 food mapping reads this, so a carb intake and its food entry rank the
    /// same twins. A food that <see cref="GlookoBatchData.FoodNumbers"/> leaves out is not among them.
    /// </summary>
    private IReadOnlyList<MappableFood> MappableFoods(GlookoBatchData batchData)
    {
        var foods = ReadFoods(batchData, deleted: false);
        var occurrences = Occurrences(
            foods,
            f => string.IsNullOrEmpty(f.Food.Guid) && f.CarbValue is { } carbs ? FoodCarbIntakeLegacyId(null, f.FoodDate, carbs) : null,
            (a, b) => TiebreakV2Foods(a.Food, b.Food));
        var nameOccurrences = Occurrences(foods, f => f.NameKey, (a, b) => FirstDifference(
            a.CarbValue.HasValue.CompareTo(b.CarbValue.HasValue), TiebreakV2Foods(a.Food, b.Food)));
        var twins = foods.Where(f => f.NameKey is not null).ToLookup(f => f.NameKey, StringComparer.Ordinal);

        // The unmeasured ids first, so a food that is left out still counts as a twin.
        List<MappableFood> ranked =
            [.. foods.Select((f, i) => f with { Occurrence = occurrences[i], UnmeasuredEntryIds = UnmeasuredIds(f, nameOccurrences[i]) })];
        return batchData.FoodNumbers is not { } numbers
            ? ranked
            : [.. ranked.Where(f => numbers.TryGet(f.Food, out _))
                .Select(f => numbers.TryGet(f.Food, out var number) ? f with { Occurrence = number.Value } : f)];

        // A food with known carbs can have been any of its twins that no food with unknown carbs is now.
        IReadOnlyList<string> UnmeasuredIds(MappableFood food, int rank)
        {
            if (food.NameKey is null)
                return [];
            var ranks = food.CarbValue is null
                ? [rank]
                : Enumerable.Range(0, twins[food.NameKey].Count()).Skip(twins[food.NameKey].Count(t => t.CarbValue is null));
            return [.. ranks.Select(r => UnmeasuredFoodEntryExternalId(food.FoodDate, food.Food.Name, r))];
        }
    }

    /// <summary>The foods of <paramref name="batchData"/> without a guid whose carbs are known, by what their ids hold.</summary>
    public IReadOnlyList<GlookoFoodGroup> FoodsWithoutGuid(GlookoBatchData batchData)
    {
        var deleted = ReadFoods(batchData, deleted: true);
        return
        [
            .. ReadFoods(batchData, deleted: false).Select(food => (Food: food, Deleted: false))
                .Concat(deleted.Select(food => (Food: food, Deleted: true)))
                .Where(f => string.IsNullOrEmpty(f.Food.Food.Guid) && f.Food.CarbValue is not null)
                .GroupBy(f => FoodCarbIntakeLegacyId(null, f.Food.FoodDate, f.Food.CarbValue!.Value), StringComparer.Ordinal)
                .Select(group => new GlookoFoodGroup(
                    group.First().Food.FoodDate, group.First().Food.CorrectedDate, group.First().Food.CarbValue!.Value,
                    Named(group.Where(f => !f.Deleted)), Named(group.Where(f => f.Deleted)))),
        ];

        static List<(GlookoFood Food, string Name)> Named(IEnumerable<(MappableFood Food, bool Deleted)> foods) =>
        [
            .. foods.Select(f => f.Food.Food).OrderBy(food => food, Comparer<GlookoFood>.Create(TiebreakV2Foods))
                .Select(food => (food, MealNameOf(food))),
        ];
    }

    private static string MealNameOf(GlookoFood food) => FirstText(food.Description, food.Name);

    /// <summary>
    /// The V2 foods that can name a carb intake, either the live ones or those Glooko marks deleted. A deleted
    /// food with a guid needs no carbs value for that.
    /// </summary>
    private List<MappableFood> ReadFoods(GlookoBatchData batchData, bool deleted)
    {
        var foods = new List<MappableFood>();
        if (batchData.Foods == null) return foods;

        foreach (var food in Records(batchData.Foods, "V2 food"))
        {
            try
            {
                if ((food.SoftDeleted == true) != deleted) continue;

                var foodDate = _timeMapper.GetRawGlookoDate(food.Timestamp, food.PumpTimestamp);
                var correctedDate = _timeMapper.GetCorrectedGlookoTime(foodDate);
                var carbValue = food.Carbs is > 0 ? food.Carbs : food.CarbohydrateGrams ?? food.Carbs;

                if (deleted ? carbValue is not > 0 && string.IsNullOrEmpty(food.Guid) : carbValue < 0) continue;

                foods.Add(new MappableFood(food, foodDate, correctedDate, carbValue, 0, []));
            }
            catch (Exception ex) when (ConnectorFaults.IsMalformedRecord(ex))
            {
                _logger.LogWarning(ex, "[{ConnectorSource}] Skipped malformed V2 food {Guid}", _connectorSource, food.Guid);
            }
        }

        return foods;
    }

    /// <summary>The foods of <paramref name="batchData"/>. A live one with no time that can be read is left out by every mapping.</summary>
    public IReadOnlyList<FeedRecord> FoodRecords(GlookoBatchData batchData) =>
    [
        .. (batchData.Foods ?? []).OfType<GlookoFood>().Select(f => Served(
            "food", f.Guid, f.PumpTimestamp, f.Timestamp, f.SoftDeleted != true, isUnread: false)),
    ];

    /// <summary>The boluses of <paramref name="batchData"/>. <see cref="MapBatchData"/> leaves out a live one with no known delivered amount.</summary>
    public IReadOnlyList<FeedRecord> DoseRecords(GlookoBatchData batchData) =>
    [
        .. (batchData.NormalBoluses ?? []).OfType<GlookoBolus>().Select(b => Served(
            "bolus", null, b.PumpTimestamp, b.Timestamp, !b.SoftDeleted && KnownUnits(b.InsulinDelivered) is not 0.0, KnownUnits(b.InsulinDelivered) is null)),
    ];

    /// <summary>The boluses of the series <see cref="MapV3Boluses"/> reads. It leaves out the insulin of one with no known dose.</summary>
    public IReadOnlyList<FeedRecord> DoseRecords(GlookoV3GraphResponse graphData)
    {
        return
        [
            .. Read(DeliveredBolusSeries, graphData.Series?.DeliveredBolus),
            .. Read(AutomaticBolusSeries, graphData.Series?.AutomaticBolus),
            .. Read(InjectionBolusSeries, graphData.Series?.InjectionBolus),
        ];

        IEnumerable<FeedRecord> Read(string series, GlookoV3BolusDataPoint?[]? points) =>
            (points ?? []).OfType<GlookoV3BolusDataPoint>().Select(b => Served(series, b.X, V3DeliveredUnits(b) is null));
    }

    /// <summary>The V3 pen doses of <paramref name="points"/>. <see cref="MapV3ManualInsulin"/> leaves out one with no known amount.</summary>
    public IReadOnlyList<FeedRecord> DoseRecords(string series, GlookoV3InsulinDataPoint?[]? points) =>
        [.. (points ?? []).OfType<GlookoV3InsulinDataPoint>().Select(p => Served(series, p.X, KnownUnits(p.ActualUnits) is null))];

    /// <summary>The pen doses of <paramref name="doses"/>. <see cref="MapSsv2InjectionInsulin"/> leaves out a live one with no known amount.</summary>
    public IReadOnlyList<FeedRecord> DoseRecords(string feed, IReadOnlyList<GlookoInjectionInsulin?> doses) =>
    [
        .. doses.OfType<GlookoInjectionInsulin>().Select(d => Served(
            feed, d.Guid, d.PumpTimestamp, d.Timestamp, !d.SoftDeleted && KnownUnits(d.InsulinDelivered) is not 0.0, KnownUnits(d.InsulinDelivered) is null)),
    ];

    /// <summary>
    /// The logged doses of <paramref name="events"/>, by the record type each is. <see cref="MapSsv2InsulinEvents"/>
    /// leaves out a live one with no known amount.
    /// </summary>
    public (IReadOnlyList<FeedRecord> Basals, IReadOnlyList<FeedRecord> Boluses) DoseRecords(
        IReadOnlyList<GlookoSsv2InsulinEvent?> events)
    {
        var byType = events.OfType<GlookoSsv2InsulinEvent>().ToLookup(
            e => IsLongActingInsulinType(e.InsulinType),
            e => Served(
                InsulinEventFeed, e.Guid, e.DisplayTime, e.EventTime, !e.SoftDeleted && KnownUnits(e.Insulin) is not 0.0, KnownUnits(e.Insulin) is null));
        return ([.. byType[true]], [.. byType[false]]);
    }

    /// <summary>
    /// The extended boluses of <paramref name="boluses"/>. <see cref="MapSsv2ExtendedBoluses"/> leaves out a live one
    /// with no known amount.
    /// </summary>
    public IReadOnlyList<FeedRecord> DoseRecords(IReadOnlyList<GlookoExtendedBolus?> boluses) =>
    [
        .. boluses.OfType<GlookoExtendedBolus>().Select(b => Served(
            ExtendedBolusKind, b.Guid, b.PumpTimestamp, b.Timestamp, !b.SoftDeleted && ExtendedUnits(b) is not 0.0, ExtendedUnits(b) is null)),
    ];

    private FeedRecord Served(string feed, long unixSeconds, bool isUnread) =>
        new(UnreadRecord.KeyOf(feed, unixSeconds), isUnread ? _timeMapper.GetCorrectedGlookoTime(unixSeconds) : null, isUnread);

    /// <summary>A record that holds something is left out for <paramref name="isUnread"/>, and also when it has no time that can be read.</summary>
    /// <remarks>
    /// Without a guid the time Glooko sent names the record, which neither a corrected amount nor an edit of the time
    /// zone history moves.
    /// </remarks>
    private FeedRecord Served(string feed, string? guid, string? pumpTime, string? time, bool holdsAny, bool isUnread)
    {
        DateTime? at = null;
        try
        {
            at = _timeMapper.GetCorrectedGlookoTime(_timeMapper.GetRawGlookoDate(time ?? "", pumpTime));
        }
        catch (Exception ex) when (ConnectorFaults.IsMalformedRecord(ex))
        {
            _logger.LogDebug(ex, "[{ConnectorSource}] A record of {Feed} has no time that can be read", _connectorSource, feed);
        }

        var sent = string.IsNullOrWhiteSpace(pumpTime) ? time : pumpTime;
        return new FeedRecord(
            UnreadRecord.KeyOf(feed, string.IsNullOrEmpty(guid) ? sent : guid), at, holdsAny && (isUnread || at is null));
    }

    /// <summary>
    /// The amount of an extended bolus: the total Glooko sent, or the sum of its two parts when the total is 0 or
    /// missing. Null when neither is known.
    /// </summary>
    /// <remarks>
    /// No captured extended bolus was at hand, so whether the parts are delivered or programmed amounts, and what a
    /// total of 0 means, is not known. <see cref="LogExtendedTotals"/> gives evidence: a total equal to the first
    /// part alone suggests that the total leaves the extended part out, and another total below the parts suggests
    /// that they are programmed amounts.
    /// </remarks>
    private static double? ExtendedUnits(GlookoExtendedBolus bolus)
    {
        var total = KnownUnits(bolus.InsulinDelivered);
        if (total > 0)
            return total;

        var (initial, extended) = (KnownUnits(bolus.InitialDelivery), KnownUnits(bolus.ExtendedDelivery));
        var parts = (initial ?? 0) + (extended ?? 0);
        return parts > 0 || (initial is not null && extended is not null) ? parts : total;
    }

    private static double? KnownUnits(double? units) => units is >= 0 and <= double.MaxValue ? units : null;

    /// <summary>The delivered amount of a V3 bolus, or null when it is unknown.</summary>
    /// <remarks>
    /// A programmed amount never stands in for the delivered one, and neither does <c>y</c> beside it: nothing in
    /// the answer shows that the bolus was completed. A programmed 0 delivered nothing. With neither amount,
    /// <c>y</c> is the dose. It is the value Glooko draws, in a series it names delivered for a pump bolus, and no
    /// programmed amount is involved. That is a judgment, not proof: no captured V3 bolus was at hand, and <c>y</c>
    /// of a carb point is not its carbs. Leaving the dose out would make insulin on board too low. What settles it
    /// is <see cref="GlookoV3BolusDoses.GraphIsDelivered"/> against <see cref="GlookoV3BolusDoses.GraphIsProgrammed"/>,
    /// which each sync logs.
    /// </remarks>
    private static double? V3DeliveredUnits(GlookoV3BolusDataPoint bolus) =>
        KnownUnits(bolus.Data?.DeliveredUnits ?? (bolus.Data?.ProgrammedUnits switch
        {
            null => bolus.Y,
            0.0 => 0.0,
            _ => null,
        }));

    /// <summary>
    /// The bolus series <see cref="MapV3Boluses"/> reads, each with how its doses were read by
    /// <see cref="V3DeliveredUnits"/>. A series with no points is left out.
    /// </summary>
    public static IReadOnlyList<GlookoV3BolusDoses> V3BolusDoses(GlookoV3GraphResponse graphData)
    {
        return
        [
            .. new[]
                {
                    Read(DeliveredBolusSeries, graphData.Series?.DeliveredBolus),
                    Read(AutomaticBolusSeries, graphData.Series?.AutomaticBolus),
                    Read(InjectionBolusSeries, graphData.Series?.InjectionBolus),
                }
                .Where(doses => doses.Boluses > 0),
        ];

        static GlookoV3BolusDoses Read(string series, GlookoV3BolusDataPoint?[]? points)
        {
            var boluses = (points ?? []).OfType<GlookoV3BolusDataPoint>().ToList();
            var withoutDelivered = boluses.Where(b => b.Data?.DeliveredUnits is null).ToList();
            var withProgrammed = withoutDelivered.Count(b => b.Data?.ProgrammedUnits is not null);
            return new GlookoV3BolusDoses(
                series,
                boluses.Count,
                withoutDelivered.Count,
                withProgrammed,
                TookGraphValue: withoutDelivered.Count(b => b.Data?.ProgrammedUnits is null && V3DeliveredUnits(b) is not null),
                Unknown: boluses.Count(b => V3DeliveredUnits(b) is null),
                GraphIsDelivered: boluses.Count(b => GraphIsOnly(b, b.Data?.DeliveredUnits, b.Data?.ProgrammedUnits)),
                GraphIsProgrammed: boluses.Count(b => GraphIsOnly(b, b.Data?.ProgrammedUnits, b.Data?.DeliveredUnits)));
        }

        static bool GraphIsOnly(GlookoV3BolusDataPoint bolus, double? amount, double? other) =>
            KnownUnits(bolus.Y) is { } y && KnownUnits(amount) is { } match && KnownUnits(other) is { } rest
            && SameUnits(y, match) && !SameUnits(y, rest);
    }

    /// <summary>
    /// Whether two amounts are the same to a hundredth of a unit, so a graph value that Glooko rounded, or that a
    /// sum left a trace in, still counts as the amount it draws. The limit is just above half a hundredth, which
    /// rounding an amount such as 0.075 changes it by.
    /// </summary>
    private static bool SameUnits(double a, double b) => Math.Abs(a - b) < 0.0051;

    /// <summary>
    /// The stored rows of the boluses and foods that <see cref="MapBatchData"/> leaves out because Glooko marks them
    /// deleted, for a move to the time this run reads. Each record holds only that time and the id its row was stored
    /// under, so it must never be published.
    /// </summary>
    /// <remarks>
    /// The id of a bolus holds the delivered amount and the carbs, so it can be made only while the deleted record
    /// still has both, and the id of a food with no guid only while it has its carbs. A live V2 bolus with no
    /// delivered amount has no stored row to name: a missing amount was read as 0, and no 0 was stored.
    /// </remarks>
    public (List<Bolus> boluses, List<CarbIntake> carbs) LeftOutRows(GlookoBatchData batchData)
    {
        var (boluses, carbs) = DeletedBolusRows(batchData);
        return (boluses, [.. carbs, .. LeftOutFoodRows(batchData)]);
    }

    private (List<Bolus> Boluses, List<CarbIntake> Carbs) DeletedBolusRows(GlookoBatchData batchData)
    {
        var deleted = (batchData.NormalBoluses ?? []).OfType<GlookoBolus>().Where(b => b.SoftDeleted).ToList();
        return (
            [
                .. StoredRows<GlookoBolus, Bolus>(
                    deleted.Where(b => KnownUnits(b.InsulinDelivered) is > 0), RawTime, (b, raw) => V2BolusId("bolus", raw, b)),
            ],
            [
                .. StoredRows<GlookoBolus, CarbIntake>(
                    deleted.Where(b => b.CarbsInput > 0), RawTime, (b, raw) => V2BolusId("carbs", raw, b)),
            ]);
    }

    /// <summary>
    /// The deleted foods with the rank each is stored under. The live foods come first: they are published under the
    /// lowest ranks (<see cref="MappableFoods"/>), so the rows the deleted twins leave behind hold the ranks above, unless
    /// <see cref="GlookoBatchData.FoodNumbers"/> says which rows those are.
    /// </summary>
    private IEnumerable<MappableFood> DeletedFoods(GlookoBatchData batchData)
    {
        var named = MappableFoods(batchData).Select(f => f.CarbIntakeLegacyId).OfType<string>().ToHashSet(StringComparer.Ordinal);
        foreach (var food in ReadFoods(batchData, deleted: true))
        {
            if (batchData.FoodNumbers is { } numbers && string.IsNullOrEmpty(food.Food.Guid))
            {
                if (numbers.TryGet(food.Food, out var number))
                    yield return food with { Occurrence = number.Value };
                continue;
            }

            var ranked = Enumerable.Range(0, string.IsNullOrEmpty(food.Food.Guid) ? int.MaxValue : 1)
                .Select(rank => food with { Occurrence = rank })
                .Where(f => named.Add(StoredCarbIntakeId(f)))
                .Take(1).ToList();
            if (ranked.Count > 0)
                yield return ranked[0];
        }
    }

    /// <summary>The id of the carb intake of <paramref name="food"/>. One with a guid has it whatever its carbs are now.</summary>
    private static string StoredCarbIntakeId(MappableFood food) =>
        FoodCarbIntakeLegacyId(food.Food.Guid, food.FoodDate, food.CarbValue ?? 0, food.Occurrence);

    /// <summary>
    /// The stored carb intakes of the foods Glooko deleted, and those <see cref="GlookoBatchData.FoodNumbers"/> gives to
    /// no food. The latter only move: that the answer lacks a food does not say that Glooko deleted it.
    /// </summary>
    private IEnumerable<CarbIntake> LeftOutFoodRows(GlookoBatchData batchData) =>
        DeletedFoods(batchData).Select(food => (Id: StoredCarbIntakeId(food), At: food.CorrectedDate))
            .Concat((batchData.FoodNumbers?.StoredCarbIntakes ?? []).Select(row => (Id: row.LegacyId, row.At)))
            .ExceptBy(MappableFoods(batchData).Select(food => food.CarbIntakeLegacyId), row => row.Id)
            .DistinctBy(row => row.Id)
            .Select(row => new CarbIntake { Timestamp = row.At, LegacyId = row.Id });

    private DateTime RawTime(GlookoBolus bolus) => _timeMapper.GetRawGlookoDate(bolus.Timestamp, bolus.PumpTimestamp);

    private DateTime RawTime(GlookoFood food) => _timeMapper.GetRawGlookoDate(food.Timestamp, food.PumpTimestamp);

    private DateTime RawTime(GlookoInjectionInsulin dose) => _timeMapper.GetRawGlookoDate(dose.Timestamp, dose.PumpTimestamp);

    private DateTime RawTime(GlookoExtendedBolus bolus) => _timeMapper.GetRawGlookoDate(bolus.Timestamp, bolus.PumpTimestamp);

    /// <remarks><c>display_time</c> wins over <c>event_time</c>: <see cref="GlookoTimeMapper.GetRawGlookoDate"/> prefers its second argument.</remarks>
    private DateTime RawTime(GlookoSsv2InsulinEvent dose) => _timeMapper.GetRawGlookoDate(dose.EventTime ?? string.Empty, dose.DisplayTime);

    /// <remarks>As for an insulin event, with the legacy timestamp field last.</remarks>
    private DateTime RawTime(GlookoSsv2CarbsEvent carbs) =>
        _timeMapper.GetRawGlookoDate(carbs.EventTime ?? carbs.Timestamp ?? string.Empty, carbs.DisplayTime);

    /// <inheritdoc cref="GlookoDeletions.UnsettledFrom{T}"/>
    public DateTime? UnsettledFrom<T>(IEnumerable<T?> records) where T : class, IGlookoDeletable =>
        GlookoDeletions.UnsettledFrom(records, record => record switch
        {
            GlookoBolus bolus => RawTime(bolus),
            GlookoFood food => RawTime(food),
            GlookoInjectionInsulin dose => RawTime(dose),
            GlookoExtendedBolus bolus => RawTime(bolus),
            GlookoSsv2InsulinEvent dose => RawTime(dose),
            GlookoSsv2CarbsEvent carbs => RawTime(carbs),
            _ => throw new NotSupportedException($"No time is known for {typeof(T).Name}."),
        });

    /// <summary>The rows of the boluses and foods of <paramref name="batchData"/> that Glooko deleted.</summary>
    /// <param name="batchData">The answer.</param>
    /// <param name="liveBoluses">The boluses mapped from it.</param>
    /// <param name="liveCarbs">The carb intakes mapped from it.</param>
    public GlookoDeletedRows DeletedRows(
        GlookoBatchData batchData, IReadOnlyList<Bolus> liveBoluses, IReadOnlyList<CarbIntake> liveCarbs)
    {
        var (boluses, carbs) = DeletedBolusRows(batchData);
        var foods = DeletedFoods(batchData).ToList();
        // A food named by its guid needs no time.
        var guids = (batchData.Foods ?? []).Where(food => food is { IsDeleted: true } && !string.IsNullOrEmpty(food.Guid))
            .Select(food => food.Guid!).ToList();
        return new GlookoDeletedRows
        {
            Boluses = Without(boluses.Select(row => row.LegacyId!), liveBoluses),
            Carbs = Without(
                carbs.Select(row => row.LegacyId!).Concat(foods.Select(StoredCarbIntakeId))
                    .Concat(guids.Select(guid => FoodCarbIntakeLegacyId(guid, default, 0))),
                liveCarbs),
            FoodEntries = foods.Select(food => food.EntryId).Concat(guids).ToHashSet(StringComparer.Ordinal),
        };
    }

    /// <summary>The rows of the pen doses that Glooko deleted, beside the live ones mapped from the same answers.</summary>
    public GlookoDeletedRows DeletedRows(
        IReadOnlyList<GlookoInjectionInsulin> injectionBasals, IReadOnlyList<GlookoInjectionInsulin> injectionBoluses,
        IReadOnlyList<BasalInjection> liveBasals, IReadOnlyList<Bolus> liveBoluses) =>
        new()
        {
            BasalInjections = Without(DeletedIds(injectionBasals, dose => InjectionId(InjectionBasalKind, dose)), liveBasals),
            Boluses = Without(DeletedIds(injectionBoluses, dose => InjectionId(InjectionBolusKind, dose)), liveBoluses),
        };

    /// <summary>The rows of the doses logged in the app that Glooko deleted. One can have been of either type.</summary>
    public GlookoDeletedRows DeletedRows(
        IReadOnlyList<GlookoSsv2InsulinEvent> insulinEvents,
        IReadOnlyList<BasalInjection> liveBasals, IReadOnlyList<Bolus> liveBoluses) =>
        new()
        {
            BasalInjections = Without(DeletedIds(insulinEvents, dose => InsulinEventId(InsulinEventBasalKind, dose)), liveBasals),
            Boluses = Without(DeletedIds(insulinEvents, dose => InsulinEventId(InsulinEventBolusKind, dose)), liveBoluses),
        };

    /// <summary>The rows of the extended boluses that Glooko deleted.</summary>
    public GlookoDeletedRows DeletedRows(
        IReadOnlyList<GlookoExtendedBolus> extendedBoluses,
        IReadOnlyList<Bolus> liveBoluses, IReadOnlyList<CarbIntake> liveCarbs) =>
        new()
        {
            Boluses = Without(DeletedIds(extendedBoluses, ExtendedBolusId), liveBoluses),
            Carbs = Without(DeletedIds(extendedBoluses, ExtendedCarbsId), liveCarbs),
        };

    /// <summary>The rows of the carbs logged in the app that Glooko deleted.</summary>
    public GlookoDeletedRows DeletedRows(
        IReadOnlyList<GlookoSsv2CarbsEvent> carbsEvents, IReadOnlyList<CarbIntake> liveCarbs) =>
        new() { Carbs = Without(DeletedIds(carbsEvents, CarbsEventId), liveCarbs) };

    private static List<string> DeletedIds<T>(IEnumerable<T?> records, Func<T, string> idOf) where T : class, IGlookoDeletable =>
        GlookoDeletions.Ids(records, idOf, deleted: true);

    private static HashSet<string> Without<T>(IEnumerable<string> ids, IEnumerable<T> live) where T : IV4Record =>
        ids.Except(live.Select(record => (record as ISyncIdentified)?.SyncIdentifier ?? record.LegacyId!), StringComparer.Ordinal)
            .ToHashSet(StringComparer.Ordinal);

    private string InjectionId(string kind, GlookoInjectionInsulin dose) =>
        !string.IsNullOrEmpty(dose.Guid)
            ? LegacyIds.Of(kind, dose.Guid)
            : LegacyIds.Hashed($"ssv2_{kind}", RawTime(dose).Ticks, $"units:{KnownUnits(dose.InsulinDelivered)}_name:{dose.Name}");

    private string InsulinEventId(string kind, GlookoSsv2InsulinEvent dose) =>
        !string.IsNullOrEmpty(dose.Guid)
            ? LegacyIds.Of(kind, dose.Guid)
            : LegacyIds.Hashed($"ssv2_{kind}", RawTime(dose).Ticks, $"units:{KnownUnits(dose.Insulin)}");

    private string CarbsEventId(GlookoSsv2CarbsEvent carbs) =>
        !string.IsNullOrEmpty(carbs.Guid)
            ? LegacyIds.Of(CarbsEventKind, carbs.Guid)
            : LegacyIds.Hashed($"ssv2_{CarbsEventKind}", RawTime(carbs).Ticks, $"carbs:{carbs.CgmCarbs}");

    private string ExtendedBolusId(GlookoExtendedBolus bolus) =>
        !string.IsNullOrEmpty(bolus.Guid)
            ? LegacyIds.Of(ExtendedBolusKind, bolus.Guid)
            : LegacyIds.Hashed($"ssv2_{ExtendedBolusKind}", RawTime(bolus).Ticks, $"insulin:{ExtendedUnits(bolus) ?? 0}");

    private string ExtendedCarbsId(GlookoExtendedBolus bolus) =>
        !string.IsNullOrEmpty(bolus.Guid)
            ? LegacyIds.Of(ExtendedCarbsKind, bolus.Guid)
            : LegacyIds.Of(ExtendedCarbsKind, RawTime(bolus).Ticks, bolus.CarbsInput.ToString(CultureInfo.InvariantCulture));

    /// <summary>
    /// As <see cref="LeftOutRows(GlookoBatchData)"/>, for the boluses <see cref="MapV3Boluses"/> leaves out because
    /// their dose is unknown. Their carbs are published, which moves them.
    /// </summary>
    /// <remarks>
    /// Such a row was stored with the programmed amount, which its id holds. A row stored while Glooko still sent
    /// another delivered amount has that amount in its id and cannot be named, and neither can one that Glooko
    /// deleted, because the graph no longer has it.
    /// </remarks>
    public List<LeftOutDose<Bolus>> LeftOutRows(GlookoV3GraphResponse graphData)
    {
        return
        [
            .. Rows(DeliveredBolusSeries, graphData.Series?.DeliveredBolus),
            .. Rows(AutomaticBolusSeries, graphData.Series?.AutomaticBolus),
            .. Rows(InjectionBolusSeries, graphData.Series?.InjectionBolus),
        ];

        List<LeftOutDose<Bolus>> Rows(string series, GlookoV3BolusDataPoint?[]? points) =>
            LeftOutDoses<GlookoV3BolusDataPoint, Bolus>(
                (points ?? []).OfType<GlookoV3BolusDataPoint>().Where(b => V3DeliveredUnits(b) is null && V3IdUnits(b) > 0),
                b => DateTimeOffset.FromUnixTimeSeconds(b.X).UtcDateTime,
                (b, raw) => V3BolusId("v3_bolus", raw, b),
                b => UnreadRecord.KeyOf(series, b.X));
    }

    /// <summary>
    /// As <see cref="LeftOutRows(GlookoBatchData)"/>, for the live pen doses with no known amount that have a guid, by
    /// which their rows are named. Without one the id holds the amount, so the row cannot be named.
    /// </summary>
    public (List<LeftOutDose<BasalInjection>> Basals, List<LeftOutDose<Bolus>> Boluses) LeftOutRows(
        IReadOnlyList<GlookoInjectionInsulin?> injectionBasals, IReadOnlyList<GlookoInjectionInsulin?> injectionBoluses)
    {
        return (Rows<BasalInjection>(injectionBasals, InjectionBasalKind), Rows<Bolus>(injectionBoluses, InjectionBolusKind));

        List<LeftOutDose<TRow>> Rows<TRow>(IReadOnlyList<GlookoInjectionInsulin?> doses, string kind) where TRow : IV4Record, new() =>
            LeftOutDoses<GlookoInjectionInsulin, TRow>(
                doses.OfType<GlookoInjectionInsulin>().Where(d => WithoutAmount(d) && !string.IsNullOrEmpty(d.Guid)),
                RawTime, (d, _) => InjectionId(kind, d), d => UnreadRecord.KeyOf(kind, d.Guid));
    }

    /// <summary>
    /// As <see cref="LeftOutRows(IReadOnlyList{GlookoInjectionInsulin}, IReadOnlyList{GlookoInjectionInsulin})"/>, for
    /// the doses logged in the app.
    /// </summary>
    public (List<LeftOutDose<BasalInjection>> Basals, List<LeftOutDose<Bolus>> Boluses) LeftOutRows(
        IReadOnlyList<GlookoSsv2InsulinEvent?> events)
    {
        var named = events.OfType<GlookoSsv2InsulinEvent>()
            .Where(e => WithoutAmount(e) && !string.IsNullOrEmpty(e.Guid))
            .ToLookup(e => IsLongActingInsulinType(e.InsulinType));
        return (Rows<BasalInjection>(true, InsulinEventBasalKind), Rows<Bolus>(false, InsulinEventBolusKind));

        List<LeftOutDose<TRow>> Rows<TRow>(bool basal, string kind) where TRow : IV4Record, new() =>
            LeftOutDoses<GlookoSsv2InsulinEvent, TRow>(
                named[basal], RawTime, (e, _) => InsulinEventId(kind, e), e => UnreadRecord.KeyOf(InsulinEventFeed, e.Guid));
    }

    /// <summary>
    /// As <see cref="LeftOutRows(IReadOnlyList{GlookoInjectionInsulin}, IReadOnlyList{GlookoInjectionInsulin})"/>, for
    /// the extended boluses. Their carbs are published, which moves them.
    /// </summary>
    public List<LeftOutDose<Bolus>> LeftOutRows(IReadOnlyList<GlookoExtendedBolus?> boluses) =>
        LeftOutDoses<GlookoExtendedBolus, Bolus>(
            boluses.OfType<GlookoExtendedBolus>().Where(b => WithoutAmount(b) && !string.IsNullOrEmpty(b.Guid)),
            RawTime, (b, _) => ExtendedBolusId(b), b => UnreadRecord.KeyOf(ExtendedBolusKind, b.Guid));

    private static bool WithoutAmount(GlookoInjectionInsulin dose) => !dose.SoftDeleted && KnownUnits(dose.InsulinDelivered) is null;

    private static bool WithoutAmount(GlookoSsv2InsulinEvent dose) => !dose.SoftDeleted && KnownUnits(dose.Insulin) is null;

    private static bool WithoutAmount(GlookoExtendedBolus dose) => !dose.SoftDeleted && ExtendedUnits(dose) is null;

    /// <summary>As <see cref="StoredRows{TRecord,TRow}"/>, each with the key its record is left out under.</summary>
    private List<LeftOutDose<TRow>> LeftOutDoses<TRecord, TRow>(
        IEnumerable<TRecord> records, Func<TRecord, DateTime> rawTime, Func<TRecord, DateTime, string> idOf,
        Func<TRecord, string> keyOf)
        where TRow : IV4Record, new() =>
        [
            .. records.SelectMany(record =>
                StoredRows<TRecord, TRow>([record], rawTime, idOf).Select(row => new LeftOutDose<TRow>(keyOf(record), row))),
        ];

    private List<TRow> StoredRows<TRecord, TRow>(
        IEnumerable<TRecord> records, Func<TRecord, DateTime> rawTime, Func<TRecord, DateTime, string> idOf)
        where TRow : IV4Record, new()
    {
        var rows = new List<TRow>();
        foreach (var record in records)
        {
            try
            {
                var raw = rawTime(record);
                rows.Add(new TRow { Timestamp = _timeMapper.GetCorrectedGlookoTime(raw), LegacyId = idOf(record, raw) });
            }
            catch (Exception ex) when (ConnectorFaults.IsMalformedRecord(ex))
            {
                _logger.LogWarning(ex, "[{ConnectorSource}] Skipped malformed bolus that is left out", _connectorSource);
            }
        }

        return rows;
    }

    /// <summary>The boluses of <paramref name="batchData"/> that Glooko does not mark deleted, for <see cref="GlookoChangedDoses"/>.</summary>
    public IReadOnlyList<GlookoDose> Doses(GlookoBatchData batchData)
    {
        var (doses, unreadable) = ReadDoses(
            (batchData.NormalBoluses ?? []).Where(bolus => bolus is not { SoftDeleted: true }),
            bolus => _timeMapper.GetRawGlookoDate(bolus.Timestamp, bolus.PumpTimestamp),
            bolus => bolus.CarbsInput,
            automatic: false,
            unitsWhileUnknown: _ => 0,
            V2BolusIds,
            bolus => bolus.InsulinDelivered ?? 0,
            bolus => bolus.InsulinDelivered is 0.0);
        return OfAnswer(doses, complete: !unreadable);
    }

    /// <summary>
    /// The boluses of the series <see cref="MapV3Boluses"/> reads and the pen boluses, for <see cref="GlookoChangedDoses"/>.
    /// A pump bolus can move between its series, so they are complete only together.
    /// </summary>
    public IReadOnlyList<GlookoDose> Doses(GlookoV3GraphResponse graphData)
    {
        var series = graphData.Series;
        (List<GlookoDose> Doses, bool Unreadable)[] pump =
        [
            Read(series?.DeliveredBolus, automatic: false),
            Read(series?.AutomaticBolus, automatic: true),
            Read(series?.InjectionBolus, automatic: false),
        ];
        return
        [
            .. OfAnswer(pump.SelectMany(read => read.Doses), complete: !pump.Any(read => read.Unreadable)),
            .. PenDoses(PenBolusKind, series?.GkInsulinBolus),
        ];

        (List<GlookoDose> Doses, bool Unreadable) Read(GlookoV3BolusDataPoint?[]? points, bool automatic)
        {
            var (doses, unreadable) = ReadDoses(
                points ?? [],
                bolus => DateTimeOffset.FromUnixTimeSeconds(bolus.X).UtcDateTime,
                bolus => bolus.Data?.CarbsInput ?? 0,
                automatic,
                bolus => bolus.Data?.ProgrammedUnits ?? bolus.Y ?? 0,
                V3BolusIds,
                V3IdUnits,
                bolus => bolus.Data?.DeliveredUnits is 0.0);
            return (doses, unreadable || points is null);
        }
    }

    /// <summary>The pen basals, for <see cref="GlookoChangedDoses"/>.</summary>
    public IReadOnlyList<GlookoDose> BasalDoses(GlookoV3GraphResponse graphData) =>
        PenDoses(PenBasalKind, graphData.Series?.GkInsulinBasal);

    /// <remarks>
    /// An amount of 0 does not give up the stored dose, as it does for a pump: only a pump reports that it delivered nothing.
    /// </remarks>
    private IReadOnlyList<GlookoDose> PenDoses(string kind, GlookoV3InsulinDataPoint?[]? points)
    {
        var byInsulin = (points ?? []).OfType<GlookoV3InsulinDataPoint>().GroupBy(point => point.InsulinName ?? string.Empty)
            .Select(ofOne => (Insulin: ofOne.Key, Read: ReadDoses(
                ofOne,
                point => DateTimeOffset.FromUnixTimeSeconds(point.X).UtcDateTime,
                carbs: _ => 0,
                automatic: false,
                unitsWhileUnknown: _ => 0,
                (raw, units, _) => new GlookoDoseIds(PenDoseId(kind, raw, units, ofOne.Key), string.Empty),
                point => KnownUnits(point.ActualUnits) ?? 0,
                deliveredNothing: _ => false)))
            .ToList();
        var complete = points?.Contains(null) != true && !byInsulin.Exists(ofOne => ofOne.Read.Unreadable);
        return [.. byInsulin.SelectMany(ofOne => OfAnswer(ofOne.Read.Doses, complete).Select(dose => dose with { Pen = ofOne.Insulin }))];
    }

    private static IReadOnlyList<GlookoDose> OfAnswer(IEnumerable<GlookoDose> doses, bool complete) =>
        [.. doses.Select(dose => dose with { Complete = complete })];

    /// <returns>The doses, and whether one of <paramref name="records"/> cannot be read.</returns>
    private (List<GlookoDose> Doses, bool Unreadable) ReadDoses<T>(
        IEnumerable<T?> records, Func<T, DateTime> rawTime, Func<T, double> carbs, bool automatic,
        Func<T, double> unitsWhileUnknown, Func<DateTime, double, double, GlookoDoseIds> ids, Func<T, double> idUnits,
        Func<T, bool> deliveredNothing)
        where T : class
    {
        var doses = new List<GlookoDose>();
        var unreadable = false;
        foreach (var record in records)
        {
            if (record is null)
            {
                unreadable = true;
                continue;
            }

            try
            {
                var raw = rawTime(record);
                var withCarbs = carbs(record);
                doses.Add(new GlookoDose(
                    raw, _timeMapper.GetCorrectedGlookoTime(raw), withCarbs, automatic,
                    ids(raw, idUnits(record), withCarbs), unitsWhileUnknown(record),
                    units => ids(raw, units, withCarbs), deliveredNothing(record), Complete: false));
            }
            catch (Exception ex) when (ConnectorFaults.IsMalformedRecord(ex))
            {
                unreadable = true;
            }
        }

        return (doses, unreadable);
    }

    /// <summary>What the sync key of a pen dose of V3 starts with. Its legacy id is a hash, which shows no kind.</summary>
    internal const string PenBolusKind = "v3_insulin_bolus";

    /// <summary>As <see cref="PenBolusKind"/>, for a basal dose.</summary>
    internal const string PenBasalKind = "v3_insulin_basal";

    private static string PenDoseId(string kind, DateTime rawTime, double units, string? insulin) =>
        LegacyIds.Hashed(kind, rawTime.Ticks, $"units:{units}_name:{insulin}");

    /// <summary>
    /// The sync key of a pen dose: its legacy id under its kind, so a change of the mode still tells it from a bolus of
    /// a pump (<see cref="Services.GlookoModeKinds"/>).
    /// </summary>
    private static string PenSyncKey(string kind, string legacyId) => LegacyIds.Of(kind, LegacyIds.SourceIdOf(legacyId));

    /// <summary>The id in <paramref name="key"/>, a sync key or a legacy id of a dose. Only the sync key of a pen dose is not that id.</summary>
    internal static string DoseIdOfKey(string key) =>
        (LegacyIds.KeyAfter(PenBolusKind, key) ?? LegacyIds.KeyAfter(PenBasalKind, key)) is { } hash ? LegacyIds.Of(hash) : key;

    private static string V2BolusId(string kind, DateTime rawTime, GlookoBolus bolus) =>
        V2BolusId(kind, rawTime, bolus.InsulinDelivered ?? 0, bolus.CarbsInput);

    private static string V2BolusId(string kind, DateTime rawTime, double units, double carbs) =>
        LegacyIds.Hashed(kind, rawTime.Ticks, $"insulin:{units}_carbs:{carbs}");

    private static GlookoDoseIds V2BolusIds(DateTime rawTime, double units, double carbs) =>
        new(V2BolusId("bolus", rawTime, units, carbs), V2BolusId("carbs", rawTime, units, carbs));

    private static string V3BolusId(string kind, DateTime rawTime, GlookoV3BolusDataPoint bolus) =>
        V3BolusId(kind, rawTime, V3IdUnits(bolus), bolus.Data?.CarbsInput ?? 0);

    private static string V3BolusId(string kind, DateTime rawTime, double units, double carbs) =>
        LegacyIds.Hashed(kind, rawTime.Ticks, $"carbs:{carbs}_insulin:{units}");

    private static GlookoDoseIds V3BolusIds(DateTime rawTime, double units, double carbs) =>
        new(V3BolusId("v3_bolus", rawTime, units, carbs), V3BolusId("v3_carbs", rawTime, units, carbs));

    /// <summary>
    /// Whether a stored carb intake came with a bolus of an answer. Carbs of a food or a meal are stored with no sync
    /// key, and an SSV2 carbs event and an extended bolus name their feed in the key.
    /// </summary>
    internal static bool IsOfBolus(CarbIntake row) =>
        row.SyncIdentifier is { } key
        && LegacyIds.KeyAfter(CarbsEventKind, key) is null
        && LegacyIds.KeyAfter(ExtendedCarbsKind, key) is null;

    /// <summary>Whether a stored carb intake is an SSV2 carbs event: carbs a person logged in the app.</summary>
    internal static bool IsOfApp(CarbIntake row) =>
        row.LegacyId is { } id && LegacyIds.KeyAfter(CarbsEventKind, id) is not null;

    /// <summary>
    /// Whether V2 cannot read stored carbs again, by what the ids show: carbs logged in the app, which V3 stores from the
    /// graph under a hash. The hash of a meal without a guid looks the same, and only its time and carbs prove it, with
    /// every offset a time zone can have tried as for <see cref="IsMealAndItsGraphPoint"/>. Carbs that nothing proves stay:
    /// a person sees carbs that are there twice, and not those that are gone.
    /// </summary>
    public static bool StaysInV2(KeyedCarbs row)
    {
        if (row.SyncIdentifier is not null || LegacyIds.KeyAfter("food", row.LegacyId) is not null
            || LegacyIds.KeyAfter("v3meal", row.LegacyId) is not null)
            return false;

        for (var offset = TimeSpan.FromHours(-12); offset <= TimeSpan.FromHours(14); offset += TimeSpan.FromMinutes(15))
        {
            if (MealCarbIntakeLegacyId(null, row.Timestamp + offset, row.Carbs) == row.LegacyId)
                return false;
        }

        return true;
    }

    /// <summary>
    /// The amount in the ids of a V3 bolus and its carbs. It is not the dose: the ids of stored rows hold it, so a
    /// bolus with an unknown dose keeps them.
    /// </summary>
    private static double V3IdUnits(GlookoV3BolusDataPoint bolus) =>
        bolus.Data?.DeliveredUnits ?? bolus.Data?.ProgrammedUnits ?? bolus.Y ?? 0;

    private CarbIntake? ToCarbIntake(MappableFood f) => f.CarbIntakeLegacyId is not { } legacyId ? null : new()
    {
        Timestamp = f.CorrectedDate,
        LegacyId = legacyId,
        Device = _connectorSource,
        Carbs = f.CarbValue!.Value,
    };

    /// <summary>
    /// The legacy id of the carb intake a V3 history meal is stored under, shared by every food of the meal.
    /// Without a guid it is built from the time Glooko sent, which no time zone history edit moves, under a kind
    /// of its own: that time can equal the corrected time in an id stored as "v3meal", and a meal whose id is
    /// already stored is skipped.
    /// </summary>
    public static string MealCarbIntakeLegacyId(string? mealGuid, DateTime rawTimestamp, double totalCarbs) =>
        !string.IsNullOrEmpty(mealGuid)
            ? LegacyIds.Of("v3meal", mealGuid)
            : LegacyIds.Hashed("v3meal_raw", rawTimestamp.Ticks, $"carbs:{totalCarbs}");

    /// <summary>
    /// The legacy id of the carb intake a point of the graph series carbAll is stored under. For the time and carbs of
    /// a history meal it is the id that meal has when it was stored from the graph instead. The graph counts whole
    /// seconds, so a fraction of one is dropped.
    /// </summary>
    public static string GraphCarbIntakeLegacyId(DateTime rawTimestamp, double carbs) =>
        LegacyIds.Hashed("v3_carball", WholeSecond(rawTimestamp).Ticks, $"carbs:{carbs}");

    /// <summary>
    /// Whether two carb intakes stored at one time with the same carbs are one history meal, stored under
    /// <paramref name="mealLegacyId"/>, and its point of the graph, stored under <paramref name="graphLegacyId"/>.
    /// </summary>
    /// <remarks>
    /// The ids hold the wall clock Glooko sent and the rows hold the instant, so every offset a time zone can have is
    /// tried. A bolus or a food of the same time and carbs has an id of another kind, which no offset gives.
    /// </remarks>
    public static bool IsMealAndItsGraphPoint(string mealLegacyId, string graphLegacyId, DateTime timestamp, double carbs)
    {
        for (var offset = TimeSpan.FromHours(-12); offset <= TimeSpan.FromHours(14); offset += TimeSpan.FromMinutes(15))
        {
            var raw = timestamp + offset;
            if (GraphCarbIntakeLegacyId(raw, carbs) == graphLegacyId)
                return LegacyIds.KeyAfter("v3meal", mealLegacyId) is not null
                    || MealCarbIntakeLegacyId(null, raw, carbs) == mealLegacyId;
        }

        return false;
    }

    private IReadOnlyList<T> Records<T>(IEnumerable<T?>? records, string recordType) where T : class =>
        ConnectorFaults.NonNullRecords(records, _logger, _connectorSource, recordType);

    /// <summary>
    /// Maps V2 batch data (NormalBoluses and Foods) to Bolus and CarbIntake records.
    /// </summary>
    public (List<Bolus> boluses, List<CarbIntake> carbs, List<DecompositionBatch> batches) MapBatchData(GlookoBatchData batchData)
    {
        var boluses = new List<Bolus>();
        var carbs = new List<CarbIntake>();
        var batches = new List<DecompositionBatch>();

        if (batchData.NormalBoluses != null)
        {
            foreach (var bolus in Records(batchData.NormalBoluses, "V2 bolus"))
            {
                try
                {
                    if (bolus.SoftDeleted) continue;

                    var bolusDate = _timeMapper.GetRawGlookoDate(bolus.Timestamp, bolus.PumpTimestamp);
                    var correctedDate = _timeMapper.GetCorrectedGlookoTime(bolusDate);

                    var insulin = KnownUnits(bolus.InsulinDelivered) ?? 0;
                    var hasInsulin = insulin > 0;
                    var hasCarbs = bolus.CarbsInput > 0;

                    Guid? correlationId = null;
                    if (hasInsulin && hasCarbs)
                    {
                        var batch = new DecompositionBatch
                        {
                            Id = LegacyIds.GroupOf(V2BolusId("bolus", bolusDate, bolus)),
                            Source = LegacyIds.Prefix,
                            SourceRecordId = V2BolusId("bolus", bolusDate, bolus),
                        };
                        batches.Add(batch);
                        correlationId = batch.Id;
                    }

                    if (hasInsulin)
                    {
                        var bolusLegacyId = V2BolusId("bolus", bolusDate, bolus);
                        boluses.Add(new Bolus
                        {
                            Timestamp = correctedDate,
                            LegacyId = bolusLegacyId,
                            // Stable (raw-timestamp-derived) key so re-correction upserts in place.
                            SyncIdentifier = bolusLegacyId,
                            Device = _connectorSource,
                            Insulin = insulin,
                            BolusType = V4BolusType.Normal,
                            Automatic = false,
                            CorrelationId = correlationId,
                        });
                    }

                    if (hasCarbs)
                    {
                        var carbLegacyId = V2BolusId("carbs", bolusDate, bolus);
                        carbs.Add(new CarbIntake
                        {
                            Timestamp = correctedDate,
                            LegacyId = carbLegacyId,
                            SyncIdentifier = carbLegacyId,
                            Device = _connectorSource,
                            Carbs = bolus.CarbsInput,
                            CorrelationId = correlationId,
                        });
                    }
                }
                catch (Exception ex) when (ConnectorFaults.IsMalformedRecord(ex))
                {
                    _logger.LogWarning(ex, "[{ConnectorSource}] Skipped malformed V2 bolus at {Timestamp}", _connectorSource, bolus.Timestamp);
                }
            }
        }

        carbs.AddRange(MappableFoods(batchData).Select(ToCarbIntake).OfType<CarbIntake>());

        return (boluses, carbs, batches);
    }

    /// <summary>
    /// Maps standalone V2 Food records to connector food entry imports for the food catalog pipeline.
    /// Each import (with its Food catalog upsert payload) flows through the existing
    /// ConnectorFoodEntryService, and comes with the legacy id of its carb intake. A food with no carbs value
    /// or 0 g has no carb intake.
    /// Filters out soft-deleted items.
    /// </summary>
    public List<GlookoFoodEntryImport> MapFoodsToConnectorEntries(GlookoBatchData batchData)
    {
        var results = new List<GlookoFoodEntryImport>();

        foreach (var mappable in MappableFoods(batchData))
        {
            var food = mappable.Food;
            try
            {
                var externalFoodId = StorableFoodId(food.ExternalId ?? food.Guid ?? string.Empty);

                results.Add(new GlookoFoodEntryImport(
                    new ConnectorFoodEntryImport
                    {
                        ConnectorSource = _connectorSource,
                        ExternalEntryId = mappable.EntryId,
                        UnmeasuredEntryIds = mappable.UnmeasuredEntryIds,
                        ExternalFoodId = externalFoodId,
                        ConsumedAt = new DateTimeOffset(mappable.CorrectedDate, TimeSpan.Zero),
                        MealName = MealNameOf(food),
                        Carbs = mappable.CarbValue?.ToDecimal(),
                        Protein = food.Protein?.ToDecimal(),
                        Fat = food.Fat?.ToDecimal(),
                        Energy = ToKilojoules(food.Calories),
                        Servings = PortionsEaten(food.NumberOfServings),
                        ServingDescription = ServingDescriptionOf(food.ServingQuantity, food.ServingUnit, food.NumberOfServings),
                        Food = BuildFoodImport(food, externalFoodId, mappable.CarbValue, PortionsEaten(food.NumberOfServings)),
                    },
                    mappable.CarbIntakeLegacyId));
            }
            catch (Exception ex) when (ConnectorFaults.IsMalformedRecord(ex))
            {
                _logger.LogWarning(ex, "[{ConnectorSource}] Skipped malformed V2 food entry {Guid}", _connectorSource, food.Guid);
            }
        }

        return results;
    }

    /// <summary>
    /// Builds a ConnectorFoodImport for upserting the food catalog record. The values Glooko sends are for the
    /// <paramref name="portions"/> eaten together, and the record holds one.
    /// </summary>
    private static ConnectorFoodImport? BuildFoodImport(
        GlookoFood food, string externalFoodId, double? carbValue, decimal portions)
    {
        if (string.IsNullOrEmpty(externalFoodId) && string.IsNullOrEmpty(food.Name))
            return null;

        return new ConnectorFoodImport
        {
            ExternalId = externalFoodId,
            Name = FirstText(food.Name, food.Description),
            BrandName = food.Brand,
            Carbs = FoodPortions.PerPortion(carbValue?.ToDecimal(), portions),
            Protein = FoodPortions.PerPortion(food.Protein?.ToDecimal(), portions),
            Fat = FoodPortions.PerPortion(food.Fat?.ToDecimal(), portions),
            Energy = FoodPortions.PerPortion(ToKilojoules(food.Calories), portions),
            Portion = (Known(food.ServingQuantity) ?? 1).ToDecimal(),
            Unit = food.ServingUnit,
            IsLoggedSize = true,
        };
    }

    private static string FirstText(params string?[] texts) =>
        texts.FirstOrDefault(text => !string.IsNullOrWhiteSpace(text)) ?? string.Empty;

    /// <summary>
    /// How many portions of the catalog food were eaten. One portion is a whole serving, of the serving quantity
    /// (<see cref="ConnectorFoodImport.Portion"/>), and not one unit of it.
    /// </summary>
    private static decimal PortionsEaten(double? numberOfServings) => (Known(numberOfServings) ?? 1).ToDecimal();

    /// <summary>A size or a count of servings, or null for one that is not above 0, which says nothing.</summary>
    private static double? Known(double? amount) => amount is > 0 ? amount : null;

    /// <summary>
    /// Whether the total of <paramref name="meal"/> shows that the values of its foods are for one serving each,
    /// and not for all the servings eaten: its carbs are the sum of the first and not of the second. Half a gram
    /// is the rounding of the total.
    /// </summary>
    private static bool ValuesAreForOneServing(GlookoV3HistoryMeal meal, IReadOnlyList<GlookoV3HistoryFood> liveFoods)
    {
        if (meal.Carbs is not { } total)
            return false;

        return !IsTotal(liveFoods.Sum(f => f.Carbs ?? 0))
            && IsTotal(liveFoods.Sum(f => (f.Carbs ?? 0) * (Known(f.NumberOfServings) ?? 1)));

        bool IsTotal(double sum) => Math.Abs(sum - total) <= 0.5;
    }

    private static decimal? ToKilojoules(double? kilocalories) =>
        (kilocalories * NutritionConstants.KilojoulesPerKilocalorie)?.ToDecimal();

    /// <summary>The whole amount logged, such as "150 g" or "2 x 150 g" (<see cref="ConnectorFoodEntry.ServingDescription"/>).</summary>
    private static string? ServingDescriptionOf(double? quantity, string? unit, double? numberOfServings)
    {
        quantity = Known(quantity);
        if (quantity == null && string.IsNullOrEmpty(unit)) return null;

        var serving = string.Join(" ", new[] { quantity?.ToString("G"), unit }.Where(part => !string.IsNullOrEmpty(part)));
        return numberOfServings is > 0 and not 1 ? $"{numberOfServings.Value:G} x {serving}" : serving;
    }

    /// <summary>
    /// Maps V3 bolus series (DeliveredBolus, AutomaticBolus, InjectionBolus) to Bolus and CarbIntake records.
    /// Manual insulin (gkInsulinBasal, gkInsulinBolus) is handled separately by <see cref="MapV3ManualInsulin"/>.
    /// </summary>
    public (List<Bolus> boluses, List<CarbIntake> carbs, List<DecompositionBatch> batches) MapV3Boluses(GlookoV3GraphResponse graphData)
    {
        var boluses = new List<Bolus>();
        var carbs = new List<CarbIntake>();
        var batches = new List<DecompositionBatch>();

        if (graphData?.Series == null)
            return (boluses, carbs, batches);

        var series = graphData.Series;

        var deliveredBoluses = Records(series.DeliveredBolus, "V3 delivered bolus").Select(b => (bolus: b, automatic: false));
        var automaticBoluses = Records(series.AutomaticBolus, "V3 automatic bolus").Select(b => (bolus: b, automatic: true));
        var injectionBoluses = Records(series.InjectionBolus, "V3 injection bolus").Select(b => (bolus: b, automatic: false));

        var allBolusSeries = deliveredBoluses.Concat(automaticBoluses).Concat(injectionBoluses);

        foreach (var (bolus, automatic) in allBolusSeries)
        {
            try
            {
                var rawTimestamp = DateTimeOffset.FromUnixTimeSeconds(bolus.X).UtcDateTime;
                var correctedTimestamp = _timeMapper.GetCorrectedGlookoTime(bolus.X);

                var insulin = V3DeliveredUnits(bolus) ?? 0;
                var carbsInput = bolus.Data?.CarbsInput ?? 0;

                var hasInsulin = insulin > 0;
                var hasCarbs = carbsInput > 0;

                Guid? correlationId = null;
                if (hasInsulin && hasCarbs)
                {
                    var batch = new DecompositionBatch
                    {
                        Id = LegacyIds.GroupOf(V3BolusId("v3_bolus", rawTimestamp, bolus)),
                        Source = LegacyIds.Prefix,
                        SourceRecordId = V3BolusId("v3_bolus", rawTimestamp, bolus),
                    };
                    batches.Add(batch);
                    correlationId = batch.Id;
                }

                if (hasInsulin)
                {
                    var v3BolusLegacyId = V3BolusId("v3_bolus", rawTimestamp, bolus);
                    boluses.Add(new Bolus
                    {
                        Timestamp = correctedTimestamp,
                        LegacyId = v3BolusLegacyId,
                        // rawTimestamp is the raw fake-UTC (stable); key the upsert on it so re-correction
                        // moves the row instead of duplicating it.
                        SyncIdentifier = v3BolusLegacyId,
                        Device = _connectorSource,
                        Insulin = insulin,
                        BolusType = V4BolusType.Normal,
                        Automatic = automatic,
                        CorrelationId = correlationId,
                    });
                }

                if (hasCarbs)
                {
                    var v3CarbLegacyId = V3BolusId("v3_carbs", rawTimestamp, bolus);
                    carbs.Add(new CarbIntake
                    {
                        Timestamp = correctedTimestamp,
                        LegacyId = v3CarbLegacyId,
                        SyncIdentifier = v3CarbLegacyId,
                        Device = _connectorSource,
                        Carbs = carbsInput,
                        CorrelationId = correlationId,
                    });
                }
            }
            catch (Exception ex) when (ConnectorFaults.IsMalformedRecord(ex))
            {
                _logger.LogWarning(ex, "[{ConnectorSource}] Error mapping V3 bolus record at X={X}", _connectorSource, bolus.X);
            }
        }

        _logger.LogInformation(
            "[{ConnectorSource}] Transformed {BolusCount} boluses and {CarbCount} carb intakes from v3 data",
            _connectorSource, boluses.Count, carbs.Count);

        return (boluses, carbs, batches);
    }

    /// <summary>
    /// Maps V3 carbAll series to CarbIntake records.
    /// These are standalone carb entries from the graph data (meals logged without a bolus wizard,
    /// or quick carb entries). Complements carbs extracted from bolus.Data.CarbsInput in MapV3Boluses.
    /// </summary>
    public List<CarbIntake> MapV3CarbAll(GlookoV3GraphResponse graphData)
    {
        var carbs = new List<CarbIntake>();

        if (graphData?.Series?.CarbAll == null)
            return carbs;

        foreach (var point in Records(graphData.Series.CarbAll, "V3 carbAll"))
        {
            try
            {
                var carbValue = point.ActualCarbs ?? 0;
                if (carbValue <= 0) continue;

                var rawTimestamp = DateTimeOffset.FromUnixTimeSeconds(point.X).UtcDateTime;
                var correctedTimestamp = _timeMapper.GetCorrectedGlookoTime(point.X);

                carbs.Add(new CarbIntake
                {
                    Timestamp = correctedTimestamp,
                    LegacyId = GraphCarbIntakeLegacyId(rawTimestamp, carbValue),
                    Device = _connectorSource,
                    Carbs = carbValue,
                });
            }
            catch (Exception ex) when (ConnectorFaults.IsMalformedRecord(ex))
            {
                _logger.LogWarning(ex, "[{ConnectorSource}] Error mapping V3 carbAll record at X={X}",
                    _connectorSource, point.X);
            }
        }

        _logger.LogInformation(
            "[{ConnectorSource}] Transformed {Count} carb intakes from v3 carbAll series",
            _connectorSource, carbs.Count);

        return carbs;
    }

    /// <summary>
    /// Maps V3 consumable change series (ReservoirChange, SetSiteChange, CgmSensorChange) to DeviceEvent
    /// records. PumpAlarms are skipped here — they are handled by GlookoSystemEventMapper.
    /// </summary>
    public List<DeviceEvent> MapV3DeviceEvents(GlookoV3GraphResponse graphData)
    {
        var deviceEvents = new List<DeviceEvent>();

        if (graphData?.Series == null)
            return deviceEvents;

        var series = graphData.Series;

        // The legacy-id kind is the series' own identity, not the DeviceEventType name: it is hashed into
        // the dedup key, so changing it would orphan every event already stored under the old spelling.
        MapV3ConsumableSeries(series.ReservoirChange, DeviceEventType.ReservoirChange, "reservoir_change", deviceEvents);
        MapV3ConsumableSeries(series.SetSiteChange, DeviceEventType.SiteChange, "site_change", deviceEvents);
        MapV3ConsumableSeries(series.CgmSensorChange, DeviceEventType.SensorChange, "sensor_change", deviceEvents);

        _logger.LogInformation(
            "[{ConnectorSource}] Transformed {Count} device events from v3 data",
            _connectorSource, deviceEvents.Count);

        return deviceEvents;
    }

    /// <summary>
    /// Appends one <see cref="DeviceEvent"/> per point of a v3 consumable-change series. The three series
    /// share a point shape and differ only in the event type they carry, so one pass covers all of them.
    /// </summary>
    /// <param name="points">The series' points, or <c>null</c> when Glooko returned no such series.</param>
    /// <param name="eventType">The device event type the series represents.</param>
    /// <param name="legacyKind">Series identity hashed into the dedup key — see the call site.</param>
    /// <param name="into">Accumulator the mapped events are appended to.</param>
    private void MapV3ConsumableSeries(
        GlookoV3ConsumableDataPoint[]? points,
        DeviceEventType eventType,
        string legacyKind,
        List<DeviceEvent> into)
    {
        if (points == null)
            return;

        foreach (var change in Records(points, $"V3 {eventType}"))
        {
            try
            {
                var rawTimestamp = DateTimeOffset.FromUnixTimeSeconds(change.X).UtcDateTime;
                var correctedTimestamp = _timeMapper.GetCorrectedGlookoTime(change.X);

                into.Add(new DeviceEvent
                {
                    Timestamp = correctedTimestamp,
                    LegacyId = LegacyIds.Hashed(legacyKind, rawTimestamp.Ticks, null),
                    Device = _connectorSource,
                    EventType = eventType,
                    Notes = change.Label,
                });
            }
            catch (Exception ex) when (ConnectorFaults.IsMalformedRecord(ex))
            {
                _logger.LogWarning(ex, "[{ConnectorSource}] Error mapping V3 {EventType} at X={X}",
                    _connectorSource, eventType, change.X);
            }
        }
    }

    /// <summary>
    /// The carbs of a live meal: its total; without one, the grams of the graph point at its time; without that, the sum
    /// of its live foods. Null when none is known, also when one food has no carbs value: a sum too low would stand for
    /// the meal for good, since a stored meal is not written again.
    /// </summary>
    private static double? MealCarbs(GlookoV3HistoryMeal meal, IReadOnlyDictionary<long, double> graph)
    {
        if (meal.Carbs is not null)
            return meal.Carbs;
        if (UploaderTimestamp.TryParse(meal.Timestamp, out var at)
            && graph.TryGetValue(at.ToUnixTimeSeconds(), out var drawn))
            return drawn;

        var foods = LiveFoods(meal).Select(food => food.Carbs.OrUnknown(ValueLimits.Grams)?.ToDecimal()).ToList();
        return foods.Count > 0 && !foods.Contains(null) ? (double)foods.Sum()!.Value : null;
    }

    /// <summary>
    /// The grams of the graph's carb points by the second they are at. A second with two different points, or with two
    /// live meals, is left out: which grams are whose is not known.
    /// </summary>
    private static Dictionary<long, double> GraphCarbs(GlookoV3GraphResponse? graphData, GlookoV3HistoriesResponse historiesData)
    {
        var shared = ExtractMeals(historiesData)
            .Where(meal => meal.SoftDeleted != true)
            .Select(meal => UploaderTimestamp.TryParse(meal.Timestamp, out var at) ? at.ToUnixTimeSeconds() : (long?)null)
            .OfType<long>().GroupBy(at => at).Where(second => second.Count() > 1).Select(second => second.Key).ToHashSet();

        return (graphData?.Series?.CarbAll ?? []).OfType<GlookoV3CarbDataPoint>()
            .Where(point => point.ActualCarbs > 0 && !shared.Contains(point.X))
            .GroupBy(point => point.X, point => point.ActualCarbs!.Value)
            .Where(second => second.Distinct().Count() == 1)
            .ToDictionary(second => second.Key, second => second.First());
    }

    private static DateTime WholeSecond(DateTime at) => at.AddTicks(-(at.Ticks % TimeSpan.TicksPerSecond));

    private static IEnumerable<GlookoV3HistoryFood> LiveFoods(GlookoV3HistoryMeal meal) =>
        (meal.Foods ?? []).OfType<GlookoV3HistoryFood>().Where(food => food.SoftDeleted != true);

    /// <summary>Whether a live meal of <paramref name="historiesData"/> has a live food.</summary>
    public static bool HasFoods(GlookoV3HistoriesResponse historiesData) =>
        ExtractMeals(historiesData).Any(meal => meal.SoftDeleted != true && LiveFoods(meal).Any());

    /// <summary>
    /// The meals of <paramref name="historiesData"/>. <see cref="MapV3HistoryMeals"/> leaves out a live one whose carbs
    /// are not known (<see cref="MealCarbs"/>).
    /// </summary>
    /// <param name="storesFoods">Whether the foods are stored, so a meal with foods is kept as foods with unknown carbs.</param>
    public IReadOnlyList<FeedRecord> MealRecords(
        GlookoV3HistoriesResponse historiesData, GlookoV3GraphResponse graphData, bool storesFoods)
    {
        var graph = GraphCarbs(graphData, historiesData);
        return
        [
            .. ExtractMeals(historiesData).Select(meal => Served(
                "history meal", meal.Guid, null, meal.Timestamp, meal.SoftDeleted != true,
                MealCarbs(meal, graph) is null && !(storesFoods && LiveFoods(meal).Any()))),
        ];
    }

    /// <summary>
    /// Maps V3 history meals to CarbIntake records.
    /// Each meal becomes one CarbIntake with the carbs of the whole meal (<see cref="MealCarbs"/>).
    /// Uses the meal guid for stable LegacyId correlation with food entries.
    /// </summary>
    public List<CarbIntake> MapV3HistoryMealsToCarbIntakes(GlookoV3HistoriesResponse historiesData) =>
        [.. MapV3HistoryMeals(historiesData).Select(meal => meal.Carbs)];

    /// <summary>
    /// As <see cref="MapV3HistoryMealsToCarbIntakes"/>, each with the id the meal has when it was stored from the graph
    /// (<see cref="GraphCarbIntakeLegacyId"/>).
    /// </summary>
    public List<(CarbIntake Carbs, string GraphLegacyId)> MapV3HistoryMeals(
        GlookoV3HistoriesResponse historiesData, GlookoV3GraphResponse? graphData = null)
    {
        var graph = GraphCarbs(graphData, historiesData);
        var carbs = new List<(CarbIntake Carbs, string GraphLegacyId)>();
        if (historiesData?.Histories == null) return carbs;

        foreach (var meal in ExtractMeals(historiesData))
        {
            try
            {
                if (meal.SoftDeleted == true) continue;

                if (MealCarbs(meal, graph) is not ({ } totalCarbs and > 0)) continue;

                if (ParseRawHistoryTimestamp(meal.Timestamp) is not { } rawTimestamp) continue;

                carbs.Add((
                    new CarbIntake
                    {
                        Timestamp = _timeMapper.GetCorrectedGlookoTime(rawTimestamp),
                        LegacyId = MealCarbIntakeLegacyId(meal.Guid, rawTimestamp, totalCarbs),
                        Device = _connectorSource,
                        Carbs = totalCarbs,
                    },
                    GraphCarbIntakeLegacyId(rawTimestamp, totalCarbs)));
            }
            catch (Exception ex) when (ConnectorFaults.IsMalformedRecord(ex))
            {
                _logger.LogWarning(ex, "[{ConnectorSource}] Skipped malformed V3 history meal {Guid}", _connectorSource, meal.Guid);
            }
        }

        _logger.LogInformation(
            "[{ConnectorSource}] Transformed {Count} carb intakes from v3 history meals",
            _connectorSource, carbs.Count);

        return carbs;
    }

    /// <summary>
    /// Maps V3 history meals to ConnectorFoodEntryImport records for the food catalog pipeline.
    /// Each food item within a meal becomes a separate ConnectorFoodEntryImport.
    /// The ExternalEntryId uses the food guid for deduplication.
    /// When V2 foods are provided, they are used to enrich the food entries with
    /// externalId (Nutritionix ID) and brand data that V3 histories doesn't include.
    /// </summary>
    public List<GlookoFoodEntryImport> MapV3HistoryMealsToConnectorEntries(
        GlookoV3HistoriesResponse historiesData,
        GlookoFood[]? v2Foods = null,
        GlookoV3GraphResponse? graphData = null)
    {
        var graph = GraphCarbs(graphData, historiesData);
        var results = new List<GlookoFoodEntryImport>();
        if (historiesData?.Histories == null) return results;

        // Build a lookup from V2 food guid → V2 food record for metadata enrichment
        var v2FoodByGuid = new Dictionary<string, GlookoFood>(StringComparer.OrdinalIgnoreCase);
        if (v2Foods != null)
        {
            foreach (var f in Records(v2Foods, "V2 food"))
            {
                if (!string.IsNullOrEmpty(f.Guid) && f.SoftDeleted != true)
                    v2FoodByGuid.TryAdd(f.Guid, f);
            }
        }

        var timesWithoutTotal = ExtractMeals(historiesData)
            .Where(meal => meal.SoftDeleted != true && string.IsNullOrEmpty(meal.Guid) && MealCarbs(meal, graph) is not > 0)
            .Select(meal => meal.Timestamp)
            .ToHashSet(StringComparer.Ordinal);

        foreach (var meal in ExtractMeals(historiesData))
        {
            try
            {
                if (meal.SoftDeleted == true) continue;

                if (ParseRawHistoryTimestamp(meal.Timestamp) is not { } rawTimestamp) continue;

                if (meal.Foods == null || meal.Foods.Length == 0) continue;

                var mealLabel = meal.MealType ?? "Meal";
                var consumedAt = new DateTimeOffset(_timeMapper.GetCorrectedGlookoTime(rawTimestamp), TimeSpan.Zero);
                var mealCarbs = MealCarbs(meal, graph) ?? 0;
                var mealCarbLegacyId = MealCarbIntakeLegacyId(meal.Guid, rawTimestamp, mealCarbs);

                var mealKey = string.IsNullOrEmpty(meal.Guid) ? mealCarbLegacyId : meal.Guid;

                // The key of a meal without a guid holds its total, so its foods had another id before Glooko sent one.
                var keyWithoutTotal = string.IsNullOrEmpty(meal.Guid) && mealCarbs > 0 && !timesWithoutTotal.Contains(meal.Timestamp)
                    ? MealCarbIntakeLegacyId(null, rawTimestamp, 0)
                    : null;

                var liveFoods = Records(meal.Foods, "V3 history food").Where(f => f.SoftDeleted != true).ToList();
                var occurrences = Occurrences(
                    liveFoods,
                    f => string.IsNullOrEmpty(f.Guid) ? V3FoodEntryExternalId(null, mealKey, f.Name) : null,
                    TiebreakV3Foods);

                var valuesAreForOneServing = ValuesAreForOneServing(meal, liveFoods);
                if (valuesAreForOneServing)
                    _logger.LogWarning(
                        "[{ConnectorSource}] The total of a V3 history meal counts the carbs of its foods once for each serving; "
                        + "kept those foods with the values sent, for one serving",
                        _connectorSource);

                for (var foodIndex = 0; foodIndex < liveFoods.Count; foodIndex++)
                {
                    var food = liveFoods[foodIndex];

                    try
                    {
                        // Try to enrich with V2 food metadata (externalId, brand)
                        var v2Match = food.Guid != null && v2FoodByGuid.TryGetValue(food.Guid, out var v2)
                            ? v2
                            : null;

                        var externalEntryId = V3FoodEntryExternalId(food.Guid, mealKey, food.Name, occurrences[foodIndex]);

                        // ExternalFoodId: prefer V2 externalId (Nutritionix ID) for proper deduplication,
                        // fall back to food name when V2 data is unavailable
                        var externalFoodId = StorableFoodId(
                            v2Match?.ExternalId ?? food.ExternalId ?? food.Name ?? string.Empty);

                        results.Add(new GlookoFoodEntryImport(
                            new ConnectorFoodEntryImport
                            {
                                ConnectorSource = _connectorSource,
                                ExternalEntryId = externalEntryId,
                                FormerExternalEntryId = string.IsNullOrEmpty(meal.Guid) && string.IsNullOrEmpty(food.Guid)
                                    ? V3SharedFoodEntryId(food.Name, occurrences[foodIndex])
                                    : null,
                                UnmeasuredEntryIds = keyWithoutTotal is not null && string.IsNullOrEmpty(food.Guid)
                                    ? [V3FoodEntryExternalId(null, keyWithoutTotal, food.Name, occurrences[foodIndex])]
                                    : [],
                                CarbIntakeLegacyId = mealCarbLegacyId,
                                ExternalFoodId = externalFoodId,
                                ConsumedAt = consumedAt,
                                MealName = mealLabel,
                                Carbs = food.Carbs?.ToDecimal(),
                                Protein = food.Protein?.ToDecimal(),
                                Fat = food.Fat?.ToDecimal(),
                                Energy = ToKilojoules(food.Calories),
                                Servings = PortionsEaten(food.NumberOfServings),
                                ServingDescription = ServingDescriptionOf(food.ServingQuantity, food.ServingUnit, food.NumberOfServings),
                                Food = BuildMergedFoodImport(
                                    food, v2Match, externalFoodId, food.Carbs,
                                    valuesAreForOneServing ? 1 : PortionsEaten(food.NumberOfServings)),
                            },
                            mealCarbLegacyId));
                    }
                    catch (Exception ex) when (ConnectorFaults.IsMalformedRecord(ex))
                    {
                        _logger.LogWarning(ex, "[{ConnectorSource}] Error mapping V3 history food item '{FoodName}'",
                            _connectorSource, food.Name);
                    }
                }
            }
            catch (Exception ex) when (ConnectorFaults.IsMalformedRecord(ex))
            {
                _logger.LogWarning(ex, "[{ConnectorSource}] Skipped malformed V3 history meal {Guid}", _connectorSource, meal.Guid);
            }
        }

        var enrichedCount = results.Count(r => !string.IsNullOrEmpty(r.Entry.Food?.BrandName) || r.Entry.ExternalFoodId != r.Entry.Food?.Name);
        _logger.LogInformation(
            "[{ConnectorSource}] Transformed {Count} food entries from v3 history meals ({Enriched} enriched with v2 metadata)",
            _connectorSource, results.Count, enrichedCount);

        return results;
    }

    /// <summary>
    /// Builds a ConnectorFoodImport for the food catalog, merging V3 history food data
    /// with V2 food metadata (externalId, brand) when available. The values are for
    /// <paramref name="portions"/> together, and the record holds one.
    /// </summary>
    private static ConnectorFoodImport? BuildMergedFoodImport(
        GlookoV3HistoryFood food, GlookoFood? v2Match, string externalFoodId, double? carbValue, decimal portions)
    {
        if (string.IsNullOrEmpty(food.Name))
            return null;

        return new ConnectorFoodImport
        {
            ExternalId = externalFoodId,
            Name = food.Name,
            BrandName = v2Match?.Brand ?? food.Brand,
            Carbs = FoodPortions.PerPortion(carbValue?.ToDecimal(), portions),
            Protein = FoodPortions.PerPortion(food.Protein?.ToDecimal(), portions),
            Fat = FoodPortions.PerPortion(food.Fat?.ToDecimal(), portions),
            Energy = FoodPortions.PerPortion(ToKilojoules(food.Calories), portions),
            Portion = (Known(food.ServingQuantity) ?? 1).ToDecimal(),
            Unit = food.ServingUnit,
            IsLoggedSize = true,
        };
    }

    /// <summary>
    /// Parses a V3 histories timestamp string as Glooko sent it: labeled as UTC but actually local time, as in V2.
    /// </summary>
    private DateTime? ParseRawHistoryTimestamp(string? timestamp)
    {
        if (string.IsNullOrWhiteSpace(timestamp)) return null;

        if (!UploaderTimestamp.TryParse(timestamp, out var parsedDate))
        {
            logger.LogWarning("Failed to parse V3 history timestamp: '{Timestamp}'", timestamp);
            return null;
        }

        return parsedDate.UtcDateTime;
    }

    /// <summary>
    /// Extracts meal items from the flat V3 histories list.
    /// The histories array contains typed entries; this filters for type == "meals"
    /// and returns the meal data from each entry's Item property.
    /// </summary>
    public static IEnumerable<GlookoV3HistoryMeal> ExtractMeals(GlookoV3HistoriesResponse historiesData)
    {
        if (historiesData?.Histories == null) yield break;

        foreach (var entry in historiesData.Histories)
        {
            if (entry is { Type: "meals", Item: not null, SoftDeleted: not true })
                yield return entry.Item;
        }
    }

    /// <summary>
    /// Maps V3 manual insulin series (gkInsulinBasal → BasalInjection, gkInsulinBolus → Bolus).
    /// These represent pen injections logged by the user, not pump-delivered insulin.
    /// Insulin names from Glooko (e.g., "Tresiba®U100", "Admelog®") are matched against
    /// the <see cref="InsulinCatalog"/> to populate <see cref="TreatmentInsulinContext"/>.
    /// </summary>
    public (List<BasalInjection> basalInjections, List<Bolus> boluses) MapV3ManualInsulin(GlookoV3GraphResponse graphData)
    {
        var basalInjections = new List<BasalInjection>();
        var boluses = new List<Bolus>();

        if (graphData?.Series == null)
            return (basalInjections, boluses);

        // Map gkInsulinBasal → BasalInjection
        if (graphData.Series.GkInsulinBasal != null)
        {
            foreach (var point in Records(graphData.Series.GkInsulinBasal, "V3 gkInsulinBasal"))
            {
                try
                {
                    if (KnownUnits(point.ActualUnits) is not (> 0 and var units)) continue;

                    var rawTimestamp = DateTimeOffset.FromUnixTimeSeconds(point.X).UtcDateTime;
                    var correctedTimestamp = _timeMapper.GetCorrectedGlookoTime(point.X);

                    var legacyId = PenDoseId(PenBasalKind, rawTimestamp, units, point.InsulinName);
                    var insulinContext = ResolveInsulinContext(point.InsulinName);

                    basalInjections.Add(new BasalInjection
                    {
                        Timestamp = correctedTimestamp,
                        LegacyId = legacyId,
                        SyncIdentifier = PenSyncKey(PenBasalKind, legacyId),
                        KeepsStoredInsulin = true,
                        Device = _connectorSource,
                        Units = units,
                        InsulinContext = insulinContext,
                    });
                }
                catch (Exception ex) when (ConnectorFaults.IsMalformedRecord(ex))
                {
                    _logger.LogWarning(ex, "[{ConnectorSource}] Error mapping V3 gkInsulinBasal at X={X}", _connectorSource, point.X);
                }
            }
        }

        // Map gkInsulinBolus → Bolus (pen bolus injection)
        if (graphData.Series.GkInsulinBolus != null)
        {
            foreach (var point in Records(graphData.Series.GkInsulinBolus, "V3 gkInsulinBolus"))
            {
                try
                {
                    if (KnownUnits(point.ActualUnits) is not (> 0 and var units)) continue;

                    var rawTimestamp = DateTimeOffset.FromUnixTimeSeconds(point.X).UtcDateTime;
                    var correctedTimestamp = _timeMapper.GetCorrectedGlookoTime(point.X);

                    var legacyId = PenDoseId(PenBolusKind, rawTimestamp, units, point.InsulinName);
                    var insulinContext = ResolveInsulinContext(point.InsulinName);

                    boluses.Add(new Bolus
                    {
                        Timestamp = correctedTimestamp,
                        LegacyId = legacyId,
                        SyncIdentifier = PenSyncKey(PenBolusKind, legacyId),
                        KeepsStoredInsulin = true,
                        Device = _connectorSource,
                        Insulin = units,
                        BolusType = V4BolusType.Normal,
                        Automatic = false,
                        InsulinType = point.InsulinName,
                        InsulinContext = insulinContext,
                    });
                }
                catch (Exception ex) when (ConnectorFaults.IsMalformedRecord(ex))
                {
                    _logger.LogWarning(ex, "[{ConnectorSource}] Error mapping V3 gkInsulinBolus at X={X}", _connectorSource, point.X);
                }
            }
        }

        _logger.LogInformation(
            "[{ConnectorSource}] Transformed {BasalCount} basal injections and {BolusCount} pen boluses from v3 manual insulin data",
            _connectorSource, basalInjections.Count, boluses.Count);

        return (basalInjections, boluses);
    }

    /// <summary>
    /// Maps the SSV2 pen-injection feeds (injection_basals → BasalInjection, injection_boluses → Bolus) —
    /// the SSV2 counterpart to <see cref="MapV3ManualInsulin"/>. Records are keyed on their stable Glooko
    /// guid (falling back to the raw fake-UTC timestamp) so re-correction upserts in place rather than
    /// duplicating. Insulin names (e.g. "Tresiba®U100") are matched against the <see cref="InsulinCatalog"/>
    /// for DIA/peak, defaulting by category when unknown.
    /// </summary>
    public (List<BasalInjection> basalInjections, List<Bolus> boluses) MapSsv2InjectionInsulin(
        IReadOnlyList<GlookoInjectionInsulin> injectionBasals,
        IReadOnlyList<GlookoInjectionInsulin> injectionBoluses)
    {
        var basalInjections = new List<BasalInjection>();
        var boluses = new List<Bolus>();

        foreach (var basal in Records(injectionBasals, "SSV2 injection basal"))
        {
            try
            {
                if (basal.SoftDeleted || KnownUnits(basal.InsulinDelivered) is not (> 0 and var units)) continue;

                var correctedTimestamp = _timeMapper.GetCorrectedGlookoTime(RawTime(basal));
                var legacyId = InjectionId(InjectionBasalKind, basal);

                basalInjections.Add(new BasalInjection
                {
                    Timestamp = correctedTimestamp,
                    LegacyId = legacyId,
                    SyncIdentifier = legacyId,
                    Device = _connectorSource,
                    Units = units,
                    InsulinContext = ResolveInsulinContext(basal.Name),
                });
            }
            catch (Exception ex) when (ConnectorFaults.IsMalformedRecord(ex))
            {
                _logger.LogWarning(ex, "[{ConnectorSource}] Skipped malformed SSV2 injection basal {Guid}", _connectorSource, basal.Guid);
            }
        }

        foreach (var bolus in Records(injectionBoluses, "SSV2 injection bolus"))
        {
            try
            {
                if (bolus.SoftDeleted || KnownUnits(bolus.InsulinDelivered) is not (> 0 and var units)) continue;

                var correctedTimestamp = _timeMapper.GetCorrectedGlookoTime(RawTime(bolus));
                var legacyId = InjectionId(InjectionBolusKind, bolus);

                boluses.Add(new Bolus
                {
                    Timestamp = correctedTimestamp,
                    LegacyId = legacyId,
                    SyncIdentifier = legacyId,
                    Device = _connectorSource,
                    Insulin = units,
                    BolusType = V4BolusType.Normal,
                    Automatic = false,
                    InsulinType = bolus.Name,
                    InsulinContext = ResolveInsulinContext(bolus.Name),
                });
            }
            catch (Exception ex) when (ConnectorFaults.IsMalformedRecord(ex))
            {
                _logger.LogWarning(ex, "[{ConnectorSource}] Skipped malformed SSV2 injection bolus {Guid}", _connectorSource, bolus.Guid);
            }
        }

        _logger.LogInformation(
            "[{ConnectorSource}] Transformed {BasalCount} basal injections and {BolusCount} pen boluses from SSV2 injection feeds",
            _connectorSource, basalInjections.Count, boluses.Count);

        return (basalInjections, boluses);
    }

    /// <summary>
    /// Maps the SSV2 <c>cgm/insulin_events</c> feed — app-logged insulin doses for CGM-only/MDI users who
    /// log doses in the app rather than via a pump. <c>insulin_type</c> selects the target: "fast_acting"/
    /// "rapid" → rapid <see cref="Bolus"/>; "long_acting"/"intermediate"/"basal" → long-acting
    /// <see cref="BasalInjection"/>; an unknown/missing type defaults to Bolus. The DIA/peak context is
    /// resolved by category (no product name is supplied by this feed). Uses <c>display_time</c> (falling
    /// back to <c>event_time</c>), keyed on the stable Glooko guid (raw-timestamp hash fallback);
    /// soft-delete aware and skips non-positive doses.
    /// </summary>
    public (List<BasalInjection> basalInjections, List<Bolus> boluses) MapSsv2InsulinEvents(
        IReadOnlyList<GlookoSsv2InsulinEvent> insulinEvents)
    {
        var basalInjections = new List<BasalInjection>();
        var boluses = new List<Bolus>();

        foreach (var evt in Records(insulinEvents, "SSV2 insulin event"))
        {
            try
            {
                if (evt.SoftDeleted || KnownUnits(evt.Insulin) is not (> 0 and var units)) continue;

                var correctedTimestamp = _timeMapper.GetCorrectedGlookoTime(RawTime(evt));

                var isBasal = IsLongActingInsulinType(evt.InsulinType);

                if (isBasal)
                {
                    var legacyId = InsulinEventId(InsulinEventBasalKind, evt);

                    basalInjections.Add(new BasalInjection
                    {
                        Timestamp = correctedTimestamp,
                        LegacyId = legacyId,
                        SyncIdentifier = legacyId,
                        Device = _connectorSource,
                        Units = units,
                    });
                }
                else
                {
                    var legacyId = InsulinEventId(InsulinEventBolusKind, evt);

                    boluses.Add(new Bolus
                    {
                        Timestamp = correctedTimestamp,
                        LegacyId = legacyId,
                        SyncIdentifier = legacyId,
                        Device = _connectorSource,
                        Insulin = units,
                        BolusType = V4BolusType.Normal,
                        Automatic = false,
                    });
                }
            }
            catch (Exception ex) when (ConnectorFaults.IsMalformedRecord(ex))
            {
                _logger.LogWarning(ex, "[{ConnectorSource}] Skipped malformed SSV2 insulin event {Guid}", _connectorSource, evt.Guid);
            }
        }

        _logger.LogInformation(
            "[{ConnectorSource}] Transformed {BasalCount} basal injections and {BolusCount} boluses from SSV2 insulin events",
            _connectorSource, basalInjections.Count, boluses.Count);

        return (basalInjections, boluses);
    }

    /// <summary>
    /// Classifies a Glooko <c>insulin_type</c> as long-acting (→ BasalInjection) vs rapid (→ Bolus).
    /// "long_acting"/"intermediate"/"basal" → true; "fast_acting"/"rapid" and any unknown/missing value
    /// → false (default to Bolus, the safer assumption for app-logged MDI doses).
    /// </summary>
    private static bool IsLongActingInsulinType(string? insulinType) =>
        (insulinType ?? string.Empty).Trim().ToLowerInvariant() switch
        {
            "long_acting" or "intermediate" or "basal" => true,
            _ => false,
        };

    /// <summary>
    /// Maps the SSV2 <c>cgm/carbs_events</c> feed (standalone app-logged carbs, not attached to a bolus)
    /// to <see cref="CarbIntake"/> records — the SSV2 counterpart to the v3 graph's <c>carbAll</c> series.
    /// Keyed on the stable Glooko guid (raw-timestamp hash fallback); skips soft-deleted and non-positive
    /// entries.
    /// </summary>
    public List<CarbIntake> MapSsv2CarbsEvents(IReadOnlyList<GlookoSsv2CarbsEvent> carbsEvents)
    {
        var carbs = new List<CarbIntake>();

        foreach (var evt in Records(carbsEvents, "SSV2 carbs event"))
        {
            try
            {
                if (evt.SoftDeleted || evt.CgmCarbs <= 0) continue;

                var correctedTimestamp = _timeMapper.GetCorrectedGlookoTime(RawTime(evt));
                var legacyId = CarbsEventId(evt);

                carbs.Add(new CarbIntake
                {
                    Timestamp = correctedTimestamp,
                    LegacyId = legacyId,
                    SyncIdentifier = legacyId,
                    Device = _connectorSource,
                    Carbs = evt.CgmCarbs,
                });
            }
            catch (Exception ex) when (ConnectorFaults.IsMalformedRecord(ex))
            {
                _logger.LogWarning(ex, "[{ConnectorSource}] Skipped malformed SSV2 carbs event {Guid}", _connectorSource, evt.Guid);
            }
        }

        _logger.LogInformation(
            "[{ConnectorSource}] Transformed {Count} carb intakes from SSV2 carbs events", _connectorSource, carbs.Count);

        return carbs;
    }

    /// <summary>
    /// Maps the SSV2 <c>pumps/extended_boluses</c> feed to <see cref="Bolus"/> records, and their carbs to
    /// <see cref="CarbIntake"/> records, also those of a bolus whose dose is not known. An extended bolus
    /// has an immediate portion (<c>initialDelivery</c>) plus a portion delivered over a duration
    /// (<c>extendedDelivery</c> across <c>extendedBolusDuration</c>): Square when all of it is the extended portion, otherwise Dual.
    /// Net-new — the v3 graph has no extended-bolus series. Keyed on the stable Glooko guid (raw-timestamp
    /// hash fallback); soft-delete aware.
    /// </summary>
    public (List<Bolus> boluses, List<CarbIntake> carbs) MapSsv2ExtendedBoluses(IReadOnlyList<GlookoExtendedBolus> extendedBoluses)
    {
        var boluses = new List<Bolus>();
        var carbs = new List<CarbIntake>();

        foreach (var eb in Records(extendedBoluses, "SSV2 extended bolus"))
        {
            try
            {
                if (eb.SoftDeleted) continue;

                var (initial, extended) = (KnownUnits(eb.InitialDelivery), KnownUnits(eb.ExtendedDelivery));
                var total = ExtendedUnits(eb) ?? 0;
                var hasCarbs = eb.CarbsInput > 0;
                if (total <= 0 && !hasCarbs) continue;

                var correctedTimestamp = _timeMapper.GetCorrectedGlookoTime(RawTime(eb));
                var legacyId = ExtendedBolusId(eb);
                Guid? correlationId = total > 0 && hasCarbs ? LegacyIds.GroupOf(legacyId) : null;

                if (hasCarbs)
                {
                    var carbLegacyId = ExtendedCarbsId(eb);
                    carbs.Add(new CarbIntake
                    {
                        Timestamp = correctedTimestamp,
                        LegacyId = carbLegacyId,
                        SyncIdentifier = carbLegacyId,
                        Device = _connectorSource,
                        Carbs = eb.CarbsInput,
                        CorrelationId = correlationId,
                    });
                }

                if (total <= 0) continue;

                var allExtended = initial is null
                    ? extended is { } part && (total < part || SameUnits(total, part))
                    : initial <= 0;
                // Known only from both parts, and not from a total with no room for the extended part beside it.
                var splitKnown = extended <= 0 || (extended > 0 && total > initial && !SameUnits(total, initial.Value));

                boluses.Add(new Bolus
                {
                    Timestamp = correctedTimestamp,
                    LegacyId = legacyId,
                    SyncIdentifier = legacyId,
                    Device = _connectorSource,
                    Insulin = total,
                    BolusType = allExtended ? V4BolusType.Square : V4BolusType.Dual,
                    Duration = eb.ExtendedBolusDuration > 0 ? eb.ExtendedBolusDuration : null,
                    ImmediateInsulin = !allExtended && splitKnown ? initial : null,
                    Automatic = false,
                    CorrelationId = correlationId,
                });
            }
            catch (Exception ex) when (ConnectorFaults.IsMalformedRecord(ex))
            {
                _logger.LogWarning(ex, "[{ConnectorSource}] Skipped malformed SSV2 extended bolus {Guid}", _connectorSource, eb.Guid);
            }
        }

        _logger.LogInformation(
            "[{ConnectorSource}] Transformed {BolusCount} extended boluses and {CarbCount} carb intakes from SSV2 data",
            _connectorSource, boluses.Count, carbs.Count);
        LogExtendedTotals(extendedBoluses);

        return (boluses, carbs);
    }

    /// <summary>
    /// Logs, as counts only, how the totals of the extended boluses that have parts compare with those parts
    /// (<see cref="ExtendedUnits"/>).
    /// </summary>
    private void LogExtendedTotals(IReadOnlyList<GlookoExtendedBolus?> extendedBoluses)
    {
        var withParts = extendedBoluses.OfType<GlookoExtendedBolus>()
            .Where(b => !b.SoftDeleted)
            .Select(b => (Total: KnownUnits(b.InsulinDelivered), Initial: KnownUnits(b.InitialDelivery) ?? 0,
                Extended: KnownUnits(b.ExtendedDelivery) ?? 0))
            .Where(b => b.Initial + b.Extended > 0)
            .ToList();
        if (withParts.Count == 0)
            return;

        var against = withParts.Where(b => b.Total > 0).ToLookup(b =>
            SameUnits(b.Total!.Value, b.Initial + b.Extended) ? "parts"
            : SameUnits(b.Total.Value, b.Initial) ? "initial"
            : b.Total < b.Initial + b.Extended ? "below" : "above");
        _logger.LogInformation(
            "[{ConnectorSource}] The totals of {Count} extended boluses with parts: {Unknown} not known, {Zero} sent as 0, "
            + "{Equal} equal to the parts, {Initial} equal to only the first part, {Below} otherwise below them, {Above} above them",
            _connectorSource, withParts.Count,
            withParts.Count(b => b.Total is null),
            withParts.Count(b => b.Total is 0.0),
            against["parts"].Count(), against["initial"].Count(), against["below"].Count(), against["above"].Count());
    }

    /// <summary>
    /// Resolves a Glooko insulin name (e.g., "Tresiba®U100", "Admelog®", "NovoLog®") to a
    /// <see cref="TreatmentInsulinContext"/> by the catalogue formulation <see cref="InsulinCatalog.MatchName"/>
    /// finds in it. A name the catalogue does not hold has no curve (<c>Dia</c> and <c>Peak</c> 0), so
    /// the tenant's insulin action time applies, as it does to a record with no context. It keeps its
    /// name as Glooko sent it, marks included, to match an insulin created from it before. Null when
    /// Glooko names no insulin.
    /// </summary>
    private static TreatmentInsulinContext? ResolveInsulinContext(string? glookoName)
    {
        if (string.IsNullOrWhiteSpace(glookoName))
            return null;

        return InsulinCatalog.MatchName(glookoName) is { } match
            ? new TreatmentInsulinContext
            {
                PatientInsulinId = Guid.Empty,
                InsulinName = match.Name,
                Dia = match.DefaultDia,
                Peak = match.DefaultPeak,
                Curve = match.Curve,
                Concentration = match.Concentration,
            }
            : new TreatmentInsulinContext { PatientInsulinId = Guid.Empty, InsulinName = glookoName, Dia = 0, Peak = 0 };
    }
}

/// <summary>The stored row of a dose that a run leaves out.</summary>
/// <param name="Key">The <see cref="UnreadRecord.Key"/> of the dose.</param>
/// <param name="Row">The time the run reads and the id the row is stored under. It must never be published.</param>
public sealed record LeftOutDose<TRow>(string Key, TRow Row);
