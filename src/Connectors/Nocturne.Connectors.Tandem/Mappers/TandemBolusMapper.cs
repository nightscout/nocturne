using Microsoft.Extensions.Logging;
using Nocturne.Connectors.Core.Utilities;
using Nocturne.Connectors.Tandem.Configurations;
using Nocturne.Connectors.Tandem.EventParser;
using Nocturne.Connectors.Tandem.Models;
using Nocturne.Core.Models.V4;

namespace Nocturne.Connectors.Tandem.Mappers;

/// <summary>The bolus-related records decomposed from a set of Tandem bolus events.</summary>
public sealed class TandemBolusResult
{
    public List<Bolus> Boluses { get; } = [];
    public List<CarbIntake> CarbIntakes { get; } = [];
    public List<BolusCalculation> BolusCalculations { get; } = [];

    /// <summary>The times of the completed boluses left out because no delivered amount is known.</summary>
    public List<DateTime> WithoutAmount { get; } = [];
}

/// <summary>
/// Reassembles Tandem's multi-message bolus events (request messages 1–3, completion, and the
/// extended <c>BOLEX</c> completion) into <see cref="Bolus"/>, <see cref="CarbIntake"/> and
/// <see cref="BolusCalculation"/> records, keyed by the pump's bolus id. Mirrors
/// <c>tconnectsync</c>'s <c>process_bolus.py</c>.
/// </summary>
public sealed class TandemBolusMapper(ILogger logger, TandemPumpClock clock, TandemPumpKey pump)
{
    private static readonly ConnectorLegacyIds LegacyIds = ConnectorLegacyIds.For<TandemConnectorConfiguration>();

    private readonly ILogger _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    private readonly TandemPumpClock _clock = clock ?? throw new ArgumentNullException(nameof(clock));

    public TandemBolusResult Map(IEnumerable<TandemPumpEvent> events)
    {
        var result = new TandemBolusResult();

        // Group every bolus message by its bolus id within its sequence group so the completion
        // event can pull in the matching request/extended messages.
        var byId = new Dictionary<(long SequenceGroup, long BolusId), Dictionary<string, TandemPumpEvent>>();
        foreach (var ev in events)
        {
            var bolusId = ev.Raw("BolusID");
            if (bolusId == null)
                continue;
            if (!byId.TryGetValue((ev.SequenceGroup, bolusId.Value), out var group))
                byId[(ev.SequenceGroup, bolusId.Value)] = group = new Dictionary<string, TandemPumpEvent>();
            group[ev.Name] = ev;
        }


        foreach (var ((sequenceGroup, bolusNumber), group) in byId)
        {
            var bolusKey = TandemMapHelpers.EventKey(pump, sequenceGroup, bolusNumber);
            if (!group.TryGetValue("LID_BOLUS_COMPLETED", out var completed))
                continue;

            group.TryGetValue("LID_BOLUS_REQUESTED_MSG1", out var msg1);
            group.TryGetValue("LID_BOLUS_REQUESTED_MSG2", out var msg2);
            group.TryGetValue("LID_BOLUS_REQUESTED_MSG3", out var msg3);
            group.TryGetValue("LID_BOLEX_COMPLETED", out var bolex);

            var (timestamp, utcOffset) = _clock.Resolve(completed);
            var correlationId = LegacyIds.GroupOf("bolus", bolusKey);

            // Record every contributing event's sequence number for provenance, as process_bolus.py does.
            var seqNums = string.Join(",", new[] { completed, msg1, msg2, msg3, bolex }
                .Where(e => e != null)
                .Select(e => e!.SeqNum.ToString()));

            var options = msg2?.EnumName("Options");
            var duration = msg2?.Num("Duration") ?? 0;
            var standardPercent = msg2?.Num("StandardPercent") ?? 100;
            var isExtended = bolex != null || duration > 0;

            // The extended (BOLEX) completion carries the extended portion's own delivered and
            // requested amounts; both totals must include it so a combo bolus whose extended
            // portion was aborted early still shows programmed vs delivered consistently.
            var delivered = KnownTotal(Amount(completed, "InsulinDelivered"), Amount(bolex, "InsulinDelivered"));

            // Null while any part has no requested amount, also an extended one that still runs: the rest alone
            // would read as a bolus that is complete.
            var requested = Amount(completed, "InsulinRequested")
                + (isExtended ? Amount(bolex, "InsulinRequested") : 0);
            var isAutomatic = options is "Automatic Bolus" or "Eating Soon Automatic Bolus";

            var bolusType = isExtended ? (standardPercent > 0 ? BolusType.Dual : BolusType.Square) : BolusType.Normal;

            if (delivered is { } insulin)
                result.Boluses.Add(new Bolus
                {
                    Timestamp = timestamp,
                    UtcOffset = utcOffset,
                    Device = TandemMapHelpers.Source,
                    CorrelationId = correlationId,
                    SyncIdentifier = LegacyIds.Of("bolus", bolusKey),
                    LegacyId = LegacyIds.Of("bolus", bolusKey),
                    Insulin = TandemMapHelpers.Round2(insulin),
                    Programmed = Rounded(requested),
                    Delivered = TandemMapHelpers.Round2(insulin),
                    BolusType = bolusType,
                    Automatic = isAutomatic,
                    Kind = isAutomatic ? BolusKind.Algorithm : BolusKind.Manual,
                    Duration = Bolus.RanFor(
                        duration > 0 ? duration : null, Amount(bolex, "InsulinDelivered"), Amount(bolex, "InsulinRequested")),
                    // Left out while the extended part runs: the pump has not said what that part gave, and an
                    // immediate part equal to the whole would read as a bolus that is complete.
                    ImmediateInsulin = bolusType is BolusType.Dual && Amount(bolex, "InsulinDelivered") is not null
                        ? Rounded(Amount(completed, "InsulinDelivered"))
                        : null,
                    PumpRecordId = seqNums,
                    AdditionalProperties = BuildNotes(options, msg2),
                });
            else
                result.WithoutAmount.Add(timestamp);

            var carbAmount = msg1?.Num("CarbAmount") ?? 0;
            if (carbAmount > 0)
                result.CarbIntakes.Add(new CarbIntake
                {
                    Timestamp = timestamp,
                    UtcOffset = utcOffset,
                    Device = TandemMapHelpers.Source,
                    CorrelationId = correlationId,
                    SyncIdentifier = LegacyIds.Of("carb", bolusKey),
                    LegacyId = LegacyIds.Of("carb", bolusKey),
                    Carbs = carbAmount,
                });

            if (msg1 != null || msg3 != null)
            {
                var bg = msg1?.Num("BG") ?? 0;
                result.BolusCalculations.Add(new BolusCalculation
                {
                    Timestamp = timestamp,
                    UtcOffset = utcOffset,
                    Device = TandemMapHelpers.Source,
                    CorrelationId = correlationId,
                    LegacyId = LegacyIds.Of("boluscalc", bolusKey),
                    CarbInput = carbAmount > 0 ? carbAmount : null,
                    BloodGlucoseInput = bg > 0 ? bg : null,
                    InsulinOnBoard = msg1?.Num("IOB"),
                    CarbRatio = msg1?.Num("CarbRatio"),
                    InsulinRecommendation = msg3?.Num("TotalBolusSize"),
                    InsulinRecommendationForCarbs = msg3?.Num("FoodBolusSize"),
                    InsulinProgrammed = Rounded(requested),
                });
            }
        }

        _logger.LogDebug(
            "Mapped {Boluses} boluses, {Carbs} carb intakes, {Calcs} bolus calculations from Tandem",
            result.Boluses.Count, result.CarbIntakes.Count, result.BolusCalculations.Count);
        return result;
    }

    /// <summary>The units <paramref name="ev"/> names, or <c>null</c> when they are missing, negative or not finite.</summary>
    private static double? Amount(TandemPumpEvent? ev, string field) =>
        ev?.Num(field) is { } units and >= 0 and < double.PositiveInfinity ? units : null;

    /// <summary>
    /// The total delivered by the immediate and the extended part, or <c>null</c> when neither is known. With one part
    /// missing it is the known one, a lower bound: leaving it out would lose insulin the pump reported.
    /// </summary>
    private static double? KnownTotal(double? immediate, double? extended) =>
        immediate is null && extended is null ? null : (immediate ?? 0) + (extended ?? 0);

    private static double? Rounded(double? units) =>
        units is { } known ? TandemMapHelpers.Round2(known) : null;

    private static Dictionary<string, object?>? BuildNotes(string? options, TandemPumpEvent? msg2)
    {
        var notes = new List<string>();
        if (!string.IsNullOrEmpty(options))
            notes.Add(options);
        if (msg2?.EnumName("UserOverride")?.StartsWith("\"Yes\"", StringComparison.Ordinal) == true)
            notes.Add("(Override)");
        if (msg2?.EnumName("DeclinedCorrection")?.StartsWith("\"Yes\"", StringComparison.Ordinal) == true)
            notes.Add("(Declined Correction)");

        return notes.Count > 0
            ? new Dictionary<string, object?> { ["notes"] = string.Join(" ", notes) }
            : null;
    }
}
