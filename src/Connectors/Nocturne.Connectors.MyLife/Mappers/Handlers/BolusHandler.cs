using System.Text.Json;
using Nocturne.Connectors.Core.Models;
using System.Text.RegularExpressions;
using Nocturne.Connectors.Core.Utilities;
using Nocturne.Connectors.MyLife.Configurations;
using Nocturne.Connectors.MyLife.Mappers.Constants;
using Nocturne.Connectors.MyLife.Mappers.Helpers;
using Nocturne.Connectors.MyLife.Models;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Connectors;
using Nocturne.Core.Models.V4;
using BolusType = Nocturne.Core.Models.V4.BolusType;

namespace Nocturne.Connectors.MyLife.Mappers.Handlers;

/// <summary>
/// Handles MyLife bolus events, creating Bolus records and optionally
/// linked CarbIntake and BolusCalculation records when applicable.
/// </summary>
internal sealed partial class BolusHandler : IMyLifeHandler
{
    private static readonly ConnectorLegacyIds LegacyIds = ConnectorLegacyIds.For<MyLifeConnectorConfiguration>();

    public bool CanHandle(MyLifeEvent ev) => IsBolus(ev);

    internal static bool IsBolus(MyLifeEvent ev) =>
        ev.EventTypeId
            is MyLifeEventType.BolusNormal
                or MyLifeEventType.BolusSquare
                or MyLifeEventType.BolusDual;

    public IEnumerable<IV4Record> Handle(MyLifeEvent ev, MyLifeContext context)
    {
        var info = MyLifeMapperHelpers.ParseInfo(ev.InformationFromDevice);
        var insulin = AmountOf(ev);
        var isCalculated = MyLifeMapperHelpers.IsCalculatedBolus(info);
        var carbs = MyLifeMapperHelpers.ResolveBolusCarbs(info);

        var hasCarbs = carbs is > 0;

        // Generate a correlation ID to link related records, with a DecompositionBatch for FK
        Guid? correlationId = null;
        if (hasCarbs || isCalculated || context.BolusesWithEntry.Contains(MyLifeMapperHelpers.BuildEventKey(ev)))
        {
            var batch = new DecompositionBatch
            {
                Id = GroupOf(ev),
                Source = LegacyIds.Prefix,
                SourceRecordId = MyLifeMapperHelpers.BuildEventKey(ev),
            };
            correlationId = batch.Id;
            context.DecompositionBatches.Add(batch);
        }

        var bolusType = ev.EventTypeId switch
        {
            MyLifeEventType.BolusSquare => BolusType.Square,
            MyLifeEventType.BolusDual => BolusType.Dual,
            _ => BolusType.Normal,
        };

        double? duration = null;
        if (
            MyLifeMapperHelpers.TryGetInfoDouble(
                info,
                MyLifeJsonKeys.DurationInMinutes,
                out var durationVal
            )
        )
            duration = durationVal;

        var results = new List<IV4Record>();

        // Create Bolus record if there's insulin
        if (insulin is { } units and > 0)
        {
            var bolus = MyLifeFactory.CreateBolus(ev, units, bolusType, duration, correlationId);
            results.Add(bolus);
        }

        // Create CarbIntake record if there are carbs
        if (hasCarbs)
        {
            var carbIntake = MyLifeFactory.CreateCarbIntake(ev, carbs!.Value, correlationId);
            results.Add(carbIntake);
        }

        // Create BolusCalculation record if this was a calculated bolus
        if (isCalculated && info.HasValue)
        {
            var bolusCalc = CreateBolusCalculation(ev, info.Value, correlationId);
            if (bolusCalc != null)
                results.Add(bolusCalc);
        }

        return results;
    }

    /// <summary>The correlation id of the records of the bolus and of the carbs that belong to it.</summary>
    internal static Guid GroupOf(MyLifeEvent bolus) => LegacyIds.GroupOf(MyLifeMapperHelpers.BuildEventKey(bolus));

    /// <summary>The insulin in U, or null when the event gives none that can be read. Its carbs are stored all the same.</summary>
    internal static double? AmountOf(MyLifeEvent ev) =>
        MyLifeMapperHelpers.TryGetInfoDouble(
            MyLifeMapperHelpers.ParseInfo(ev.InformationFromDevice), MyLifeJsonKeys.AmountOfBolus, out var amount)
        && amount >= 0
            ? amount
            : null;

    /// <remarks>Not under <see cref="MyLifeMapperHelpers.BuildEventKey"/>, which holds the amount as mylife sent it.</remarks>
    internal static FeedRecord ServedRecordOf(MyLifeEvent ev) => new(
        UnreadRecord.KeyOf("bolus", ev.EventTypeId, ev.EventDateTime),
        MyLifeMapperHelpers.ToUnixMilliseconds(ev.EventDateTime).ToUtcDateTime(),
        IsUnread: !ev.Deleted && AmountOf(ev) is null);

    /// <summary>
    /// The boluses mylife marks as deleted, of any age, which are no longer missing. One it replaced by a live event of
    /// the same type and time is not here, since that event decides.
    /// </summary>
    internal static IEnumerable<FeedRecord> DeletedRecordsOf(IReadOnlyCollection<MyLifeEvent> events)
    {
        var live = events.Where(ev => !ev.Deleted && IsBolus(ev)).Select(ev => ServedRecordOf(ev).Key).ToHashSet(StringComparer.Ordinal);
        return events.Where(ev => ev.Deleted && IsBolus(ev)).Select(ServedRecordOf).Where(record => !live.Contains(record.Key));
    }

    /// <summary>The fields of a bolus event that the handler reads.</summary>
    private static readonly HashSet<string> ReadFields =
    [
        MyLifeJsonKeys.AmountOfBolus, MyLifeJsonKeys.DurationInMinutes, MyLifeJsonKeys.BolusIsCalculated,
        MyLifeJsonKeys.SuggestedMealBolus, MyLifeJsonKeys.CalcBg, MyLifeJsonKeys.CalcIob, .. MyLifeMapperHelpers.BolusCarbNames,
    ];

    /// <summary>
    /// The names of the fields of a dual bolus that nothing reads. One of them may be the part given at once, which
    /// no event seen so far names. A name that is not a plain identifier is left out, since these are logged.
    /// </summary>
    internal static IEnumerable<string> UnreadDualFields(MyLifeEvent ev) =>
        ev.EventTypeId == MyLifeEventType.BolusDual && MyLifeMapperHelpers.ParseInfo(ev.InformationFromDevice) is { } info
            ? info.EnumerateObject().Select(field => field.Name).Where(name => !ReadFields.Contains(name) && FieldName().IsMatch(name))
            : [];

    [GeneratedRegex(@"\A[A-Za-z_][A-Za-z0-9_]{0,63}\z")]
    private static partial Regex FieldName();

    private static BolusCalculation? CreateBolusCalculation(
        MyLifeEvent ev,
        JsonElement info,
        Guid? correlationId
    )
    {
        double? bgInput = null;
        var carbInput = MyLifeMapperHelpers.ResolveBolusCarbs(info);
        double? iob = null;
        double? forCarbs = null;

        // Extract calculator inputs from the info JSON
        if (MyLifeMapperHelpers.TryGetInfoDouble(info, MyLifeJsonKeys.CalcBg, out var bg))
            bgInput = bg;

        if (MyLifeMapperHelpers.TryGetInfoDouble(info, MyLifeJsonKeys.CalcIob, out var iobVal))
            iob = iobVal;

        if (
            MyLifeMapperHelpers.TryGetInfoDouble(
                info,
                MyLifeJsonKeys.SuggestedMealBolus,
                out var suggested
            )
        )
            forCarbs = suggested;

        // Only create a calculation record if we have meaningful input
        if (bgInput == null && carbInput == null && forCarbs == null)
            return null;

        return MyLifeFactory.CreateBolusCalculation(
            ev,
            bgInput,
            carbInput,
            iob,
            forCarbs,
            correlationId
        );
    }
}
