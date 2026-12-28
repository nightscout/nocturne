using Nocturne.Connectors.CareLink.Configurations;
using Nocturne.Connectors.CareLink.Models;
using Nocturne.Connectors.CareLink.Utilities;
using Nocturne.Connectors.Core.Utilities;
using Nocturne.Connectors.Core.Models;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Connectors;
using Nocturne.Core.Models.V4;
using BolusType = Nocturne.Core.Models.V4.BolusType;

namespace Nocturne.Connectors.CareLink.Mappers;

/// <summary>
/// Maps the CareLink periodic-payload <c>markers</c> into typed v4 treatment records:
/// INSULIN → <see cref="Bolus"/>, MEAL → <see cref="CarbIntake"/>,
/// AUTO_BASAL_DELIVERY → <see cref="TempBasal"/> (<see cref="TempBasalOrigin.Algorithm"/>).
/// </summary>
/// <remarks>
/// Pure functions. The caller computes <c>pumpOffsetMs</c> once per sync via
/// <see cref="CareLinkPumpOffset.Resolve"/> and every marker timestamp is parsed
/// against it, mirroring <see cref="CareLinkSensorGlucoseMapper"/>. Dedup keys are built from stable
/// fields only (never the array <c>index</c>, which is position-dependent and reshuffles per sync).
/// </remarks>
public static class CareLinkTreatmentMapper
{
    private static readonly ConnectorLegacyIds LegacyIds = ConnectorLegacyIds.For<CareLinkConnectorConfiguration>();

    private const string InsulinMarker = "INSULIN";
    private const string MealMarker = "MEAL";
    private const string AutoBasalMarker = "AUTO_BASAL_DELIVERY";
    private const string Autocorrection = "AUTOCORRECTION";

    /// <summary>The SmartGuard cycle an auto-basal micro-dose is delivered over, in minutes.</summary>
    private const int DefaultAutoBasalIntervalMinutes = 5;

    /// <summary>
    /// The longest gap to the next auto-basal that still ends this one there: a SmartGuard cycle and
    /// a minute of drift. A longer gap holds cycles with no auto-basal marker (manual mode, a suspend,
    /// lost contact), so the delivery keeps its own cycle and no temp basal covers the gap.
    /// </summary>
    private const int MaxAutoBasalIntervalMinutes = DefaultAutoBasalIntervalMinutes + 1;

    /// <param name="served">
    /// Takes every bolus marker. One with no known delivered amount is left out, and so is one that delivered something at
    /// a time that cannot be read.
    /// </param>
    public static List<Bolus> MapBoluses(
        CareLinkData data, double pumpOffsetMs, ICollection<FeedRecord>? served = null)
    {
        if (data.Markers is not { Count: > 0 })
            return [];

        var deviceName = DeviceName(data);
        var results = new List<Bolus>();

        foreach (var marker in data.Markers.Where(m => IsType(m, InsulinMarker)))
        {
            var timestamp = CareLinkTimestampParser.ParseSgTimestamp(marker.DateTime, pumpOffsetMs);
            var bolusType = MapBolusType(marker.BolusType);
            var programmed = (marker.ProgrammedFastAmount ?? 0) + (marker.ProgrammedExtendedAmount ?? 0);
            var delivered = (marker.DeliveredFastAmount ?? 0) + (marker.DeliveredExtendedAmount ?? 0);
            var isUnread = !DeliveredAmountKnown(marker, bolusType) || (timestamp is null && delivered > 0);
            // The time as the pump sent it: the corrected one moves when the pump's offset is learned anew.
            served?.Add(new FeedRecord(
                UnreadRecord.KeyOf("insulin", marker.Id?.ToString() ?? bolusType.ToString(), marker.DateTime), timestamp, isUnread));
            if (isUnread || timestamp is null)
                continue;

            if (programmed <= 0 && delivered <= 0)
                continue;

            var mills = timestamp.Value.ToMills();
            var automatic = string.Equals(marker.ActivationType, Autocorrection, StringComparison.OrdinalIgnoreCase);
            var idPart = marker.Id?.ToString() ?? ContentKey(bolusType, programmed, delivered);

            results.Add(new Bolus
            {
                Timestamp = timestamp.Value,
                Device = deviceName,
                Insulin = delivered,
                Programmed = ProgrammedAmountKnown(marker, bolusType) ? programmed : null,
                Delivered = delivered,
                BolusType = bolusType,
                Automatic = automatic,
                Kind = automatic ? BolusKind.Algorithm : BolusKind.Manual,
                Duration = bolusType is BolusType.Square or BolusType.Dual
                    ? Bolus.RanFor(marker.ProgrammedDuration, marker.DeliveredExtendedAmount, marker.ProgrammedExtendedAmount)
                    : null,
                // Left out when the extended part is not reported: an immediate part equal to the whole would read
                // as a bolus that is complete.
                ImmediateInsulin = bolusType is BolusType.Dual && marker.DeliveredExtendedAmount is not null
                    ? marker.DeliveredFastAmount
                    : null,
                SyncIdentifier = $"carelink:insulin:{idPart}:{mills}",
            });
        }

        return results;
    }

    public static List<CarbIntake> MapCarbIntakes(CareLinkData data, double pumpOffsetMs)
    {
        if (data.Markers is not { Count: > 0 })
            return [];

        var deviceName = DeviceName(data);
        var results = new List<CarbIntake>();

        foreach (var marker in data.Markers.Where(m => IsType(m, MealMarker)))
        {
            if (marker.Amount is not { } carbs || carbs <= 0)
                continue;

            var timestamp = CareLinkTimestampParser.ParseSgTimestamp(marker.DateTime, pumpOffsetMs);
            if (timestamp == null)
                continue;

            var mills = timestamp.Value.ToMills();

            results.Add(new CarbIntake
            {
                Timestamp = timestamp.Value,
                Device = deviceName,
                Carbs = carbs,
                AbsorptionTime = null,
                SyncIdentifier = $"carelink:meal:{mills}:{carbs}",
            });
        }

        return results;
    }

    /// <param name="served">
    /// Takes every automatic basal marker. One with no amount is left out, and so is one that is not known to have delivered
    /// nothing at a time that cannot be read.
    /// </param>
    public static List<TempBasal> MapTempBasals(
        CareLinkData data, double pumpOffsetMs, ICollection<FeedRecord>? served = null)
    {
        if (data.Markers is not { Count: > 0 })
            return [];

        var deviceName = DeviceName(data);

        // One group for each start, because the start is the key: the deliveries of one instant are one record.
        var markers = data.Markers
            .Where(m => IsType(m, AutoBasalMarker))
            .Select(m => (Marker: m, Timestamp: CareLinkTimestampParser.ParseSgTimestamp(m.DateTime, pumpOffsetMs)))
            .ToList();
        foreach (var (marker, timestamp) in markers)
            served?.Add(new FeedRecord(
                UnreadRecord.KeyOf("autobasal", marker.Id, marker.DateTime), timestamp,
                IsUnread: marker.BolusAmount is null || (timestamp is null && marker.BolusAmount != 0)));

        var basals = markers
            .Where(x => x.Timestamp != null)
            .GroupBy(x => x.Timestamp!.Value, x => x.Marker)
            .OrderBy(x => x.Key)
            .ToList();

        var results = new List<TempBasal>(basals.Count);

        for (var i = 0; i < basals.Count; i++)
        {
            var start = basals[i].Key;
            if (DeliveredUnits(basals[i]) is not { } deliveredUnits)
                continue;

            var next = i + 1 < basals.Count ? basals[i + 1].Key : (DateTime?)null;
            var end = next is { } following && (following - start).TotalMinutes <= MaxAutoBasalIntervalMinutes
                ? following
                : start.AddMinutes(DefaultAutoBasalIntervalMinutes);

            // Over the length stored, however short: a reader takes the dose as rate times length.
            var rate = deliveredUnits * 60.0 / (end - start).TotalMinutes;
            var key = AutoBasalKey(start);

            results.Add(new TempBasal
            {
                StartTimestamp = start,
                EndTimestamp = end,
                Device = deviceName,
                Rate = rate,
                Origin = TempBasalOrigin.Algorithm,
                LegacyId = key,
                SyncIdentifier = key,
            });
        }

        return results;
    }

    /// <summary>
    /// The units of the deliveries of one instant, or null when none has an amount. A marker sent twice, by
    /// its id or by its amount when it has none, counts once.
    /// </summary>
    private static double? DeliveredUnits(IEnumerable<CareLinkMarker> deliveries)
    {
        var amounts = deliveries
            .Where(m => m.BolusAmount is not null)
            .DistinctBy(m => (m.Id, Amount: m.Id is null ? m.BolusAmount : null))
            .Select(m => m.BolusAmount!.Value)
            .ToList();
        return amounts.Count > 0 ? amounts.Sum() : null;
    }

    /// <summary>
    /// The legacy id and sync key of the auto-basal starting at <paramref name="start"/>. Keyed on
    /// the start alone, not the marker id, so the stored row carries everything needed to derive it
    /// (the <c>CareLinkTempBasalLegacyIds</c> migration backfills it from <c>start_timestamp</c>), and
    /// the span and rate stay free to change once the next marker bounds it.
    /// </summary>
    private static string AutoBasalKey(DateTime start) =>
        LegacyIds.Of("autobasal", start.ToMills());

    private static bool IsType(CareLinkMarker marker, string type) =>
        string.Equals(marker.Type, type, StringComparison.OrdinalIgnoreCase);

    private static string DeviceName(CareLinkData data) =>
        $"CareLink {data.MedicalDeviceFamily ?? "Unknown"}";

    /// <summary>
    /// Whether the part a bolus of <paramref name="bolusType"/> delivers through is reported: the fast part
    /// of a normal bolus, the extended part of a square one, either part of a dual one.
    /// </summary>
    /// <remarks>
    /// A dual bolus with one delivered part missing is stored with the part that is known, a lower bound
    /// of what it delivered: skipping it would lose insulin the pump reported.
    /// </remarks>
    private static bool DeliveredAmountKnown(CareLinkMarker marker, BolusType bolusType) => bolusType switch
    {
        BolusType.Square => marker.DeliveredExtendedAmount is not null,
        BolusType.Dual => marker.DeliveredFastAmount is not null || marker.DeliveredExtendedAmount is not null,
        _ => marker.DeliveredFastAmount is not null,
    };

    /// <summary>
    /// Whether every part a bolus of <paramref name="bolusType"/> delivers through has a programmed amount. One
    /// part of a dual bolus alone would read as a smaller bolus that is complete.
    /// </summary>
    private static bool ProgrammedAmountKnown(CareLinkMarker marker, BolusType bolusType) => bolusType switch
    {
        BolusType.Square => marker.ProgrammedExtendedAmount is not null,
        BolusType.Dual => marker.ProgrammedFastAmount is not null && marker.ProgrammedExtendedAmount is not null,
        _ => marker.ProgrammedFastAmount is not null,
    };

    /// <summary>The part that names a bolus with no id in its key: its type and an amount.</summary>
    /// <remarks>
    /// Most INSULIN markers carry a stable pump event id. Without one the amount keeps two boluses of one
    /// instant apart, and the programmed amount is the one that holds still while the bolus runs. The pump
    /// runs one extended bolus at a time, so an extended bolus with no programmed amount needs none.
    /// </remarks>
    private static string ContentKey(BolusType bolusType, double programmed, double delivered) =>
        FormattableString.Invariant(
            $"{bolusType}:{(bolusType is BolusType.Normal && programmed <= 0 ? delivered : programmed)}");

    private static BolusType MapBolusType(string? bolusType) => bolusType?.ToUpperInvariant() switch
    {
        "SQUARE" => BolusType.Square,
        "DUAL" => BolusType.Dual,
        _ => BolusType.Normal,
    };
}
