using System.Text.Json;
using Microsoft.Extensions.Logging;
using Nocturne.Connectors.Core.Models;
using Nocturne.Connectors.Tidepool.Configurations;
using Nocturne.Connectors.Tidepool.Models;
using Nocturne.Core.Models.Connectors;
using Nocturne.Core.Models.V4;
using Nocturne.Connectors.Core.Utilities;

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

        var bolusByTime = mappedBoluses
            .Where(b => b.Mapped.Insulin > 0)
            .GroupBy(b => b.Source.Time!.Value)
            .ToDictionary(
                g => g.Key,
                g => g.OrderByDescending(b => b.Mapped.Insulin)
                    .ThenBy(b => b.Source.Id, StringComparer.Ordinal)
                    .First().Mapped);
        var bolusById = mappedBoluses
            .Where(b => b.Mapped.Insulin > 0 && !string.IsNullOrEmpty(b.Source.Id))
            .DistinctBy(b => b.Source.Id)
            .ToDictionary(b => b.Source.Id!, b => b.Mapped, StringComparer.Ordinal);

        var given = mappedCarbs.Where(c => c.Mapped.Carbs > 0).ToList();
        foreach (var (food, carbs) in given.Where(c => !IsWizard(c.Source)))
        {
            if (bolusByTime.TryGetValue(food.Time!.Value, out var bolus))
                bolus.CorrelationId = carbs.CorrelationId = Batch(food.Id);
        }

        var wizards = given.Where(c => IsWizard(c.Source)).ToList();
        foreach (var (wizard, carbs) in wizards)
        {
            var bolus = BolusIdOf(wizard) is { } id && bolusById.TryGetValue(id, out var named)
                ? named
                : bolusByTime.GetValueOrDefault(wizard.Time!.Value);
            if (bolus is not null)
                carbs.CorrelationId = bolus.CorrelationId ??= Batch(wizard.Id);
        }

        // Of the copies Tidepool holds of one dose the first counts, so the one in the group of a meal comes first.
        return new TidepoolTreatments(
            [.. mappedBoluses.Select(b => b.Mapped).OrderBy(b => b.CorrelationId is null)], [.. mappedCarbs.Select(c => c.Mapped)], batches)
        {
            CarbsInExchanges = (foods ?? []).Count(food => food is { Time: not null } && IsInExchanges(food)),
            MealEntries = MealEntriesOf(wizards, [.. given.Where(c => !IsWizard(c.Source))]),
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

    /// <summary>The foods that repeat the carbs of a wizard, one for each. Such a food joins the group of the wizard.</summary>
    private static List<MealEntry> MealEntriesOf(
        List<(TidepoolFood Source, CarbIntake Mapped)> wizards, List<(TidepoolFood Source, CarbIntake Mapped)> foods)
    {
        var free = Named(foods);
        var entries = new List<MealEntry>();
        // Both in the order of time, so that no wizard takes the only food of a later one.
        foreach (var wizard in Named(wizards))
        {
            if (free.Find(food => Repeats(food, wizard)) is not { } food)
                continue;

            free.Remove(food);
            food.CorrelationId = wizard.CorrelationId ?? food.CorrelationId;
            entries.Add(EntryOf(food, wizard));
        }

        return entries;

        // Records without an id share one key, which would make a food its own wizard.
        static List<CarbIntake> Named(List<(TidepoolFood Source, CarbIntake Mapped)> records) =>
        [
            .. records.Select(record => record.Mapped).Where(record => record.SyncIdentifier is not null)
                .DistinctBy(record => record.LegacyId)
                .OrderBy(record => record.Timestamp).ThenBy(record => record.LegacyId, StringComparer.Ordinal),
        ];
    }

    internal static bool IsBeside(CarbIntake food, CarbIntake wizard) =>
        (food.Timestamp - wizard.Timestamp).Duration() <= SameMealWindow;

    internal static bool Repeats(CarbIntake food, CarbIntake wizard) =>
        IsBeside(food, wizard) && Math.Abs(food.Carbs - wizard.Carbs) < 0.01;

    internal static MealEntry EntryOf(CarbIntake food, CarbIntake wizard) =>
        new(food.LegacyId!, food.Carbs, Deleted: false, [new MealBolus(wizard.LegacyId!, NamesCarbs: true, Deleted: false)]);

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
    /// <summary>The foods that repeat the carbs of a wizard, for <see cref="MealCarbs"/>.</summary>
    public IReadOnlyList<MealEntry> MealEntries { get; init; } = [];

    /// <summary>How many wizards were left out because their carbs are not in grams.</summary>
    public int CarbsInExchanges { get; init; }
}
